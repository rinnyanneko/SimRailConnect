// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Motion;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.State;
using SimRailConnect.Mqtt.Transport;

namespace SimRailConnect.Mqtt;

/// <summary>
/// Connects to SimRail's MQTT broker, detects the vehicle, publishes an immutable <see cref="TrainState"/>
/// and drives traction/brake/emergency brake. Events are raised on background threads.
/// </summary>
/// <remarks>
/// Locking: <c>gate</c> guards all mutable state (short, synchronous sections only; publishes and events happen
/// outside it). <c>sendLock</c> serialises every control write: the arbiter call that produces writes and the
/// publish of those writes happen under it, so a control tick's writes can never land after emergency-brake writes.
/// Lock order is sendLock → gate → arbiter; the arbiter's read callback reads the thread-safe store only.
/// Every link loss or vehicle change bumps <c>epoch</c>; a control write captured under an older epoch is dropped, unless
/// it is already being sent when the change arrives.
/// Events are raised one after another in the order of the snapshots, by whichever thread gets there first.
/// </remarks>
public sealed class SimRailMqttClient : IAsyncDisposable
{
    private const string RequestTopic = "request_topics";
    private const string CatalogResponseTopic = "request_topics_response";
    private const string InputTopicPrefix = "physics_input_";

    // How long the extra connection of AttachInputsAsync stays open. The game took input again within 0.2 s of it
    // (measured 2026-12-28, INT6).
    private static readonly TimeSpan AttachTime = TimeSpan.FromMilliseconds(300);

    // How long the broker may take to answer the subscription; without one no message ever arrives.
    private static readonly TimeSpan SubscribeTimeout = TimeSpan.FromSeconds(2);

    private readonly SimRailMqttOptions options;
    private readonly IMqttTransport transport;
    private readonly Func<IMqttTransport> extraTransport;
    private readonly TimeProvider time;
    private readonly ProfileResolver resolver;
    private readonly TopicStore store = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly StopTargetTracker stopTarget = new();

    // Guarded by gate.
    private bool linkUp;
    private int epoch;
    private ConnectionState connection = ConnectionState.Disconnected;
    private ResolvedProfile? profile;
    private ControlArbiter? arbiter;
    private DistanceTracker? distance;
    private string? designation;
    private string? trainsetName;
    private bool catalogHasInputs;
    private CancellationTokenSource? catalogLoopOf; // the lifetime a catalog loop runs for
    private DateTimeOffset lastCatalogRequest;
    private bool reassertEmergency;
    private bool inputsDetached;
    private bool attachingInputs;
    private DateTimeOffset lastAttach;
    private CancellationTokenSource? recoveryCts;
    private Task? recovery;
    private CancellationTokenSource? lifetime;
    private Task? starting;
    private Task? reconnectLoop;
    private Task? controlLoop;
    private PeriodicTimer? controlTimer;
    private bool disposed;

    // Snapshots whose events are still to be raised, oldest first. Guarded by gate.
    private readonly Queue<Snapshot> unraised = new();
    private bool raising;

    private TrainState current = TrainState.Disconnected;
    private int controlTicks;

    /// <summary>Creates a client using the MQTTnet transport.</summary>
    public SimRailMqttClient(SimRailMqttOptions options)
        : this(options, new MqttNetTransport())
    {
    }

    internal SimRailMqttClient(SimRailMqttOptions options, IMqttTransport transport, Func<IMqttTransport>? extraTransport = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ClientId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ReconnectInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.CatalogRetryInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.CatalogPollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ControlInterval, TimeSpan.Zero);
        if (options.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(options), "Port must be 1-65535");

        this.options = options;
        this.transport = transport;
        this.extraTransport = extraTransport ?? (() => new MqttNetTransport());
        time = options.TimeProvider;
        resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(options.ProfileDirectory));
        Controls = new TrainControls(this);
        StopTarget = new StopTargetControl(this);
        Raw = new RawAccess(store);
        transport.MessageReceived += OnMessageAsync;
        transport.Disconnected += OnTransportDisconnectedAsync;
    }

    /// <summary>Latest immutable snapshot; safe to read from any thread.</summary>
    public TrainState Current => Volatile.Read(ref current);

    /// <summary>Raised (on a background thread) after every new snapshot.</summary>
    public event EventHandler<TrainState>? StateChanged;

    /// <summary>Raised (on a background thread) when <see cref="TrainState.Connection"/> changes.</summary>
    public event EventHandler<ConnectionState>? ConnectionChanged;

    public TrainControls Controls { get; }

    public StopTargetControl StopTarget { get; }

    public RawAccess Raw { get; }

    /// <summary>The vehicle profile currently in use (merged with the general profile), or null when none is selected yet.</summary>
    public VehicleProfile? ActiveProfile
    {
        get
        {
            lock (gate) return profile?.Effective;
        }
    }

    /// <summary>Number of completed control-loop ticks (tests).</summary>
    internal int ControlTicks => Volatile.Read(ref controlTicks);

    /// <summary>
    /// Makes one connection attempt, then starts the background reconnect and control loops.
    /// <paramref name="ct"/> cancels only the start-up; the loops run until <see cref="StopAsync"/> or dispose.
    /// An unreachable broker is normal (no session running) and is not an error.
    /// Returns without a connection when <see cref="StopAsync"/> is called meanwhile.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        CancellationTokenSource run;
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (lifetime is not null) throw new InvalidOperationException("already started");
            lifetime = run = new CancellationTokenSource();
            controlTimer = new PeriodicTimer(options.ControlInterval, time);
            starting = connecting.Task;
        }

        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Token);
            await TryConnectOnceAsync(startup.Token).ConfigureAwait(false);
            lock (gate)
            {
                if (lifetime == run)
                {
                    reconnectLoop = ReconnectLoopAsync(run.Token);
                    controlLoop = ControlLoopAsync(controlTimer!, run.Token);
                }
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Stopped meanwhile: StopAsync waits for this start and then disconnects.
        }
        catch (Exception)
        {
            connecting.SetResult();
            await StopRunAsync(run).ConfigureAwait(false);
            throw;
        }
        finally
        {
            connecting.TrySetResult();
        }
    }

    /// <summary>
    /// Stops the loops and disconnects. Does not release the brake on the caller's behalf: an emergency brake release
    /// that is still running ends with the brake applied again. Waits for work in progress, so an event handler may
    /// await it but must not block on it.
    /// </summary>
    public Task StopAsync()
    {
        CancellationTokenSource? run;
        lock (gate) run = lifetime;
        return run is null ? Task.CompletedTask : StopRunAsync(run);
    }

    private async Task StopRunAsync(CancellationTokenSource run)
    {
        Task?[] work;
        PeriodicTimer? timer;
        lock (gate)
        {
            if (lifetime != run) return;
            lifetime = null;
            // The recovery too: it has to let go of a held button and put the brake back while the link is still up.
            work = [starting, reconnectLoop, controlLoop, recovery];
            timer = controlTimer;
            starting = null;
            reconnectLoop = null;
            controlLoop = null;
            recovery = null;
            controlTimer = null;
        }

        await run.CancelAsync().ConfigureAwait(false);
        timer?.Dispose();
        foreach (var t in work)
        {
            if (t is null) continue;
            try { await t.ConfigureAwait(false); }
            catch (Exception) { /* loops end with cancellation */ }
        }
        try { await transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { /* already gone */ }
        OnLinkLost();
        run.Dispose();
    }

    /// <summary>Releases control if engaged and connected, then stops and disposes the transport.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
        }
        bool engaged;
        lock (gate) engaged = linkUp && arbiter is { IsEngaged: true };
        if (engaged)
        {
            try { await ReleaseAsync().ConfigureAwait(false); }
            catch (Exception) { /* best effort */ }
        }
        await StopAsync().ConfigureAwait(false);
        lock (gate) disposed = true;
        transport.MessageReceived -= OnMessageAsync;
        transport.Disconnected -= OnTransportDisconnectedAsync;
        try { await transport.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* best effort */ }
    }

    // ---- connection lifecycle ----

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.ReconnectInterval, time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                bool up;
                lock (gate) up = linkUp;
                if (up && transport.IsConnected) continue;
                OnLinkLost(); // in case the transport dropped without raising Disconnected
                await TryConnectOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Keep the loop alive; the next iteration retries.
            }
        }
    }

    private async Task TryConnectOnceAsync(CancellationToken ct)
    {
        bool ok;
        try
        {
            ok = await transport.TryConnectAsync(options.Host, options.Port, options.ClientId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            ok = false;
        }
        if (!ok) return;

        lock (gate)
        {
            linkUp = true;
            epoch++;
            connection = ConnectionState.Connecting;
            RebuildLocked();
        }
        Raise();

        try
        {
            using var timeout = new CancellationTokenSource(SubscribeTimeout, time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await transport.SubscribeAsync("#", either.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The link dropped, or it is useless without a subscription: give it up, the reconnect loop makes a new one.
            try { await transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* already gone */ }
            OnLinkLost();
            ct.ThrowIfCancellationRequested();
            return;
        }

        lock (gate)
        {
            if (!linkUp) return;
            if (connection == ConnectionState.Connecting) connection = ConnectionState.Connected;
            RebuildLocked();
        }
        Raise();
        await RequestCatalogAsync().ConfigureAwait(false);
    }

    private Task OnTransportDisconnectedAsync()
    {
        OnLinkLost();
        return Task.CompletedTask;
    }

    /// <summary>Link lost: cancel recovery, forget everything, no writes. Idempotent.</summary>
    private void OnLinkLost()
    {
        lock (gate)
        {
            if (!linkUp) return;
            linkUp = false;
            ForgetVehicleLocked();
            store.Clear();
            connection = ConnectionState.Disconnected;
            RebuildLocked();
        }
        Raise();
    }

    /// <summary>Drops the vehicle: no writes, emergency back to Off, distance and stop target reset.</summary>
    private void ForgetVehicleLocked()
    {
        epoch++;
        recoveryCts?.Cancel();
        recoveryCts = null;
        arbiter?.Reset();
        arbiter = null;
        profile = null;
        designation = null;
        trainsetName = null;
        distance?.Reset();
        distance = null;
        stopTarget.Cancel();
        catalogHasInputs = false;
        inputsDetached = false;
    }

    /// <summary>
    /// Another vehicle, or none (the catalog lost its inputs) although the connection stays. Everything known about the
    /// old one is dropped. The game pushes the new one's trainset/* right after its name and designation, and the
    /// catalog requested next has the rest.
    /// </summary>
    private void VehicleChangedLocked()
    {
        ForgetVehicleLocked();
        store.RemovePrefix("physics_");
        store.RemovePrefix("trainset/");
        connection = ConnectionState.Connected;
    }

    private void SelectProfileLocked(ResolvedProfile resolved)
    {
        profile = resolved;
        arbiter = new ControlArbiter(resolved.Effective, store.GetNumber, time);
        distance = new DistanceTracker(resolved.Effective.Readings.ContainsKey(ReadingKeys.Odometer));
        if (catalogHasInputs) connection = ConnectionState.Ready;
    }

    /// <summary>Requests the catalog and makes sure the catalog loop runs.</summary>
    private async Task RequestCatalogAsync()
    {
        lock (gate) lastCatalogRequest = time.GetUtcNow();
        try
        {
            await transport.PublishAsync(RequestTopic, Encoding.UTF8.GetBytes("all"), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not connected; the next connection requests again.
        }
        ScheduleCatalogRetry();
    }

    /// <summary>Starts the catalog loop unless one is running since the last start (an older one is about to end).</summary>
    private void ScheduleCatalogRetry()
    {
        CancellationTokenSource run;
        CancellationToken token;
        lock (gate)
        {
            if (lifetime is null || catalogLoopOf == lifetime || !linkUp) return;
            catalogLoopOf = run = lifetime;
            token = run.Token;
        }
        _ = CatalogRetryLoopAsync(run, token);
    }

    /// <summary>
    /// Re-requests the catalog every CatalogRetryInterval while connected but not Ready: covers a catalog without
    /// inputs (vehicle not loaded yet) as well as a lost request or response. While Ready it requests one every
    /// CatalogPollInterval, to notice that the vehicle was unloaded; while the game takes no input although its AI
    /// driver is off, every CatalogRetryInterval again.
    /// </summary>
    private async Task CatalogRetryLoopAsync(CancellationTokenSource run, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(options.CatalogRetryInterval, time, token).ConfigureAwait(false);
                lock (gate)
                {
                    if (!linkUp)
                    {
                        if (catalogLoopOf == run) catalogLoopOf = null;
                        return;
                    }
                    var now = time.GetUtcNow();
                    var waiting = inputsDetached && IsAiDrivingLocked() == false;
                    if (connection == ConnectionState.Ready && !waiting && now - lastCatalogRequest < options.CatalogPollInterval) continue;
                    lastCatalogRequest = now;
                }
                try
                {
                    await transport.PublishAsync(RequestTopic, Encoding.UTF8.GetBytes("all"), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Keep looping while the link is up; a dropped link ends the loop on the next check.
                }
            }
        }
        catch (Exception)
        {
            // Cancelled (stop/dispose) or an unexpected fault: never surface as an unobserved task exception.
            lock (gate)
            {
                if (catalogLoopOf == run) catalogLoopOf = null;
            }
        }
    }

    // ---- incoming messages ----

    private async Task OnMessageAsync(string topic, ReadOnlyMemory<byte> payload)
    {
        try
        {
            var value = PayloadCodec.Decode(payload.Span);
            if (value is not { } v) return;
            if (topic == CatalogResponseTopic)
            {
                if (v.Text is { } json) await OnCatalogAsync(json).ConfigureAwait(false);
                return;
            }
            // The game never pushes inputs; anything on physics_input_* is the broker echoing our own raw-float writes
            // (which may even decode as text). Input values come only from the catalog and our writes.
            if (topic.StartsWith(InputTopicPrefix, StringComparison.Ordinal)) return;

            var now = time.GetUtcNow();
            var requestCatalog = false;
            var reassert = false;
            lock (gate)
            {
                if (!linkUp) return;
                reassertEmergency = false;
                if (topic == ReadingKeys.VehicleDesignationTopic) requestCatalog = OnDesignationLocked(AsText(v));
                else if (topic == ReadingKeys.TrainsetNameTopic) requestCatalog = OnNameLocked(AsText(v));
                var aiDroveBefore = IsAiDrivingLocked();
                store.SetPushed(topic, v, now);
                var aiDrives = IsAiDrivingLocked();
                if (aiDrives == true && aiDroveBefore != true) arbiter?.AiTookOver();
                // It was switched off: the handles are where it left them. Find out at once where that is, and whether
                // the game takes our input.
                if (aiDrives == false && aiDroveBefore == true)
                {
                    reassertEmergency = StartOverLocked();
                    requestCatalog = true;
                }
                FeedDistanceLocked(topic, v, now);
                reassert = reassertEmergency;
                reassertEmergency = false;
                RebuildLocked();
            }
            Raise();
            // Not awaited: the receive path must never wait for the send lock.
            if (reassert) _ = ReassertEmergencyAsync();
            if (requestCatalog) await RequestCatalogAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A bad message must never break the receive path.
        }
    }

    /// <summary>Whether the game's AI drives the train; null while unknown.</summary>
    private bool? IsAiDrivingLocked() =>
        profile is not null
        && profile.Effective.Readings.TryGetValue(ReadingKeys.IsBotDriving, out var map)
        && store.GetNumber(map.Topic) is { } v
            ? v >= 0.5f
            : null;

    private static string? AsText(TopicValue v) =>
        v.Text ?? v.Number?.ToString(CultureInfo.InvariantCulture);

    /// <summary>Returns true when the catalog should be requested again.</summary>
    private bool OnDesignationLocked(string? value)
    {
        if (value is null) return false;
        var d = value.Trim();
        if (d.Length == 0 || d == designation) return false;

        var resolved = resolver.ResolveByDesignation(d);
        if (designation is not null)
        {
            // A different designation: the vehicle changed.
            VehicleChangedLocked();
        }
        else if (profile is not null && resolved.IsKnown && profile.Effective.Id != resolved.Effective.Id
            && !(IsEmergencyLatchedLocked() && !HasEmergency(resolved.Effective)))
        {
            // First designation contradicts the catalog-prefix pick: same vehicle, better profile.
            // Swap the profile without writes but keep the store (physics_* outputs are pushed only once).
            // An unknown designation keeps the prefix pick (general would lose the mappings and drop a latched EB),
            // and so does a profile without an emergency brake while the EB is latched.
            reassertEmergency = SwapProfileLocked(resolved);
        }
        designation = d;
        if (profile is null) SelectProfileLocked(resolved);
        return true;
    }

    private bool IsEmergencyLatchedLocked() => arbiter is { } a && a.Emergency != EmergencyBrakeState.Off;

    private static bool HasEmergency(VehicleProfile p) =>
        p.Commands.Emergency is { } eb && p.Handles.ContainsKey(eb.Handle);

    private bool OnNameLocked(string? name)
    {
        if (name is null) return false;
        if (trainsetName is not null && trainsetName != name)
        {
            // A new vehicle: the designation we saw belongs to the previous one. Forget it and let the re-requested
            // catalog pick by prefix; a designation pushed afterwards still applies.
            VehicleChangedLocked();
            trainsetName = name;
            return true;
        }
        trainsetName = name;
        return false;
    }

    /// <summary>
    /// Replaces the profile of the same vehicle: control is dropped without writes, the store is kept.
    /// A latched emergency brake (Active, Recovering or RecoveryFailed) carries over: the new arbiter is latched
    /// immediately (so no tick can compute non-EB writes) and <see cref="ReassertEmergencyAsync"/> publishes the new
    /// profile's EB writes. Returns true when that re-assertion is needed.
    /// </summary>
    private bool SwapProfileLocked(ResolvedProfile resolved)
    {
        var emergency = arbiter?.Emergency ?? EmergencyBrakeState.Off;
        epoch++;
        recoveryCts?.Cancel();
        recoveryCts = null;
        arbiter?.Reset();
        distance?.Reset();
        stopTarget.Cancel();
        SelectProfileLocked(resolved);
        return arbiter!.CarryEmergency(emergency);
    }

    /// <summary>
    /// Publishes the current profile's EB writes through the normal guarded path: after a profile swap, and when the
    /// game's AI driver was switched off or the game takes input again.
    /// </summary>
    private async Task ReassertEmergencyAsync()
    {
        try
        {
            await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // Skip if the EB was released (or the link/vehicle changed) before we got the lock.
                if (TryContext(out var a, out _, out var e)) await PublishAllAsync(a.EmergencyWrites(), e).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
            RebuildAndRaise();
        }
        catch (Exception)
        {
            // Never surface as an unobserved task exception.
        }
    }

    private void FeedDistanceLocked(string topic, TopicValue v, DateTimeOffset now)
    {
        if (distance is null || profile is null || v.Number is not float raw) return;
        var readings = profile.Effective.Readings;
        if (readings.TryGetValue(ReadingKeys.Speed, out var speed) && speed.Topic == topic)
            distance.OnSpeed(raw * speed.Scale + speed.Offset, now);
        if (readings.TryGetValue(ReadingKeys.Odometer, out var odo) && odo.Topic == topic)
            distance.OnOdometer(raw * odo.Scale + odo.Offset, now);
    }

    private Task OnCatalogAsync(string json)
    {
        var catalog = CatalogParser.Parse(json);
        var now = time.GetUtcNow();
        bool retry;
        var reassert = false;
        CancellationToken? attach = null;
        lock (gate)
        {
            if (!linkUp) return Task.CompletedTask;
            retry = catalog is null || !catalog.HasInputs;
            // Only after this vehicle showed inputs: right after a designation the catalog may not have them yet.
            if (catalog is { HasInputs: false } && catalogHasInputs) VehicleChangedLocked();
            if (!retry) reassert = UpdateInputsDetachedLocked(catalog!);
            if (catalog is not null) store.MergeCatalog(catalog, now);
            if (!retry)
            {
                catalogHasInputs = true;
                // No profile lists the designation (e.g. a new variant): the topics the vehicle uses still identify it.
                if (profile is not { IsKnown: true } && resolver.ResolveByCatalog(catalog!) is { } resolved)
                {
                    if (profile is null) SelectProfileLocked(resolved);
                    else if (resolved.IsKnown) SwapProfileLocked(resolved);
                }
                if (profile is not null) connection = ConnectionState.Ready;
                attach = BeginAttachLocked(now);
            }
            RebuildLocked();
        }
        Raise();
        if (retry) ScheduleCatalogRetry();
        // Not awaited: the receive path must never wait for the send lock or for another connection.
        if (reassert) _ = ReassertEmergencyAsync();
        if (attach is { } token) _ = AttachInputsAsync(token);
        return Task.CompletedTask;
    }

    // ---- after the game's AI driver ----
    // The AI moves the handles itself. A write by any client while it drives is ignored and makes the game take no input
    // at all, also after the AI is switched off, until a new client connects (measured 2026-12-28, INT6).

    /// <summary>
    /// The handles are no longer where we wrote them: our writes are forgotten, so the control loop writes the current
    /// demands again. Returns true when a latched emergency brake has to be written again too.
    /// </summary>
    private bool StartOverLocked()
    {
        store.ForgetWritten();
        arbiter?.InputsReturned();
        return arbiter?.Emergency is EmergencyBrakeState.Active or EmergencyBrakeState.RecoveryFailed;
    }

    /// <summary>Follows whether the game takes input; when it does again, see <see cref="StartOverLocked"/>.</summary>
    private bool UpdateInputsDetachedLocked(Catalog catalog)
    {
        var returned = inputsDetached && !catalog.InputsDetached;
        inputsDetached = catalog.InputsDetached;
        return returned && StartOverLocked();
    }

    /// <summary>The token for <see cref="AttachInputsAsync"/> when it is needed now, otherwise null.</summary>
    private CancellationToken? BeginAttachLocked(DateTimeOffset now)
    {
        // Not while the AI drives: the game would take our input for a moment, against its own driver.
        if (!inputsDetached || attachingInputs || lifetime is null || IsAiDrivingLocked() != false) return null;
        if (now - lastAttach < options.CatalogRetryInterval) return null;
        attachingInputs = true;
        lastAttach = now;
        return lifetime.Token;
    }

    /// <summary>
    /// Makes the game take MQTT input again once its AI driver is off: any new client connection does that, for all
    /// clients. The extra connection neither subscribes nor publishes. The catalog requested at the end shows
    /// whether it worked; if not, the catalog loop leads here again.
    /// </summary>
    private async Task AttachInputsAsync(CancellationToken token)
    {
        try
        {
            // An id of its own: the broker drops the older connection of an id that connects again.
            await using var extra = extraTransport();
            if (await extra.TryConnectAsync(options.Host, options.Port, options.ClientId + "-attach", token).ConfigureAwait(false))
            {
                await Task.Delay(AttachTime, time, token).ConfigureAwait(false);
                await extra.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            await RequestCatalogAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Stopped, or no second connection possible: the catalog loop tries again while it is needed.
        }
        finally
        {
            lock (gate) attachingInputs = false;
        }
    }

    // ---- state ----

    private readonly record struct Snapshot(TrainState New, TrainState Old);

    /// <summary>Makes the new snapshot current. The caller calls <see cref="Raise"/> once it has left the lock.</summary>
    private void RebuildLocked()
    {
        TrainState state;
        if (!linkUp)
        {
            state = TrainState.Disconnected;
        }
        else
        {
            var now = time.GetUtcNow();
            var dist = distance?.GetDistance(now);
            var source = distance?.Source ?? DistanceSource.IntegratedSpeed;
            var carry = new TrainState
            {
                DistanceMeters = dist,
                DistanceSource = dist is null ? null : source,
                StopTarget = stopTarget.Get(dist?.Value, source),
                Emergency = arbiter?.Emergency ?? EmergencyBrakeState.Off,
                IsEngaged = arbiter?.IsEngaged ?? false,
                SpeedRegulator = arbiter?.SpeedRegulatorSnapshot(),
            };
            state = TrainStateBuilder.Build(store, profile, designation, connection, carry);
        }
        unraised.Enqueue(new Snapshot(state, Interlocked.Exchange(ref current, state)));
    }

    private void RebuildAndRaise()
    {
        lock (gate) RebuildLocked();
        Raise();
    }

    /// <summary>
    /// Raises the events of all snapshots not raised yet. When another thread is already at it (or this one, from a
    /// handler), that one raises them: handlers never see an older state after a newer one.
    /// </summary>
    private void Raise()
    {
        while (true)
        {
            Snapshot snap;
            lock (gate)
            {
                if (raising || !unraised.TryDequeue(out snap)) return;
                raising = true;
            }
            if (snap.New.Connection != snap.Old.Connection) Invoke(ConnectionChanged, snap.New.Connection);
            Invoke(StateChanged, snap.New);
            lock (gate) raising = false;
        }
    }

    private void Invoke<T>(EventHandler<T>? handler, T arg)
    {
        if (handler is null) return;
        foreach (var d in handler.GetInvocationList())
        {
            try { ((EventHandler<T>)d)(this, arg); }
            catch (Exception) { /* a faulty subscriber must not break the client */ }
        }
    }

    // ---- control loop ----

    private async Task ControlLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await TickAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // One failed tick must not end control; the next tick recomputes from scratch.
                }
                Interlocked.Increment(ref controlTicks);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task TickAsync()
    {
        bool armed;
        await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ControlArbiter? a;
            int e;
            double? speedKmh;
            bool aiDrives;
            lock (gate)
            {
                a = linkUp ? arbiter : null;
                e = epoch;
                speedKmh = current.SpeedKmh?.Value;
                aiDrives = IsAiDrivingLocked() == true;
            }
            if (a is not null)
            {
                // A regulator key press (value after a release to 0) differs from the last written value, so the
                // dedupe below never swallows a re-press.
                foreach (var w in a.Compute(speedKmh, aiDrives))
                {
                    if (store.Get(w.Topic) is { Source: RawSource.Written } last && Exact.Same(last.Value.Number, w.Value)) continue;
                    await PublishControlAsync(w.Topic, w.Value, e).ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            // Publish failure: the link is going down; the disconnect path resets control.
        }
        finally
        {
            sendLock.Release();
        }

        lock (gate) armed = linkUp && stopTarget.Get(0, DistanceSource.IntegratedSpeed) is not null;
        if (armed) RebuildAndRaise(); // keep the integrated stop-target countdown moving
    }

    /// <summary>Publishes one control write. Caller holds <see cref="sendLock"/>. Returns false when the epoch moved on.</summary>
    private async Task<bool> PublishControlAsync(string topic, float value, int writeEpoch)
    {
        lock (gate)
        {
            if (!linkUp || epoch != writeEpoch) return false;
        }
        await transport.PublishAsync(topic, PayloadCodec.EncodeFloat(value), CancellationToken.None).ConfigureAwait(false);
        lock (gate)
        {
            if (linkUp && epoch == writeEpoch) store.SetWritten(topic, value, time.GetUtcNow());
        }
        return true;
    }

    /// <summary>Publishes writes under the send lock (caller holds it); false if any was not delivered.</summary>
    private async Task<bool> PublishAllAsync(IReadOnlyList<PendingWrite> writes, int writeEpoch)
    {
        var ok = true;
        foreach (var w in writes)
        {
            try
            {
                if (!await PublishControlAsync(w.Topic, w.Value, writeEpoch).ConfigureAwait(false)) ok = false;
            }
            catch (Exception)
            {
                ok = false;
            }
        }
        return ok;
    }

    private bool TryContext(out ControlArbiter a, out VehicleProfile p, out int e)
    {
        lock (gate)
        {
            e = epoch;
            if (linkUp && arbiter is not null && profile is not null)
            {
                a = arbiter;
                p = profile.Effective;
                return true;
            }
            a = null!;
            p = null!;
            return false;
        }
    }

    // ---- controls (called by TrainControls / StopTargetControl) ----

    internal ControlResult Engage()
    {
        if (!TryContext(out var a, out _, out _)) return ControlResult.NotConnected;
        var r = a.Engage();
        RebuildAndRaise();
        return r;
    }

    internal async Task<ControlResult> ReleaseAsync()
    {
        if (!TryContext(out _, out _, out _)) return ControlResult.NotConnected;
        ControlResult result;
        await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!TryContext(out var a, out _, out var e)) return ControlResult.NotConnected;
            var (r, writes) = a.Release();
            result = await PublishAllAsync(writes, e).ConfigureAwait(false) ? r : ControlResult.NotConnected;
        }
        finally
        {
            sendLock.Release();
        }
        RebuildAndRaise();
        return result;
    }

    internal ControlResult SetDemand(bool traction, double level)
    {
        if (!TryContext(out var a, out _, out _)) return ControlResult.NotConnected;
        return traction ? a.SetTraction(level) : a.SetBrake(level);
    }

    internal bool HasSpeedRegulator => TryContext(out var a, out _, out _) && a.HasSpeedRegulator;

    /// <summary>Changes state only; the control loop writes. Rebuilds the snapshot on success (SpeedRegulator).</summary>
    internal ControlResult SetSpeedTarget(double kmh)
    {
        if (!TryContext(out var a, out _, out _)) return ControlResult.NotConnected;
        var r = a.SetSpeedTarget(kmh);
        if (r == ControlResult.Ok) RebuildAndRaise();
        return r;
    }

    internal ControlResult Coast()
    {
        if (!TryContext(out var a, out _, out _)) return ControlResult.NotConnected;
        var r = a.Coast();
        if (r == ControlResult.Ok) RebuildAndRaise();
        return r;
    }

    internal async Task<ControlResult> EmergencyOnAsync()
    {
        if (!TryContext(out _, out _, out _)) return ControlResult.NotConnected;
        // Stop an in-flight recovery before taking the lock, so none of its later writes can follow the EB writes.
        CancelRecovery();
        ControlResult result;
        await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!TryContext(out var a, out _, out var e)) return ControlResult.NotConnected;
            var (r, writes) = a.EmergencyOn();
            // A recovery installed between the first cancel and the latch must not run either.
            CancelRecovery();
            result = await PublishAllAsync(writes, e).ConfigureAwait(false) ? r : ControlResult.NotConnected;
        }
        finally
        {
            sendLock.Release();
        }
        RebuildAndRaise();
        return result;
    }

    private void CancelRecovery()
    {
        lock (gate)
        {
            recoveryCts?.Cancel();
            recoveryCts = null;
        }
    }

    /// <remarks>
    /// An explicit release always writes, even when the state is Off (after a reconnect or restart the in-game handle
    /// may still be at EB). While a recovery is already running it returns Ok and starts nothing.
    /// Begin, the no-recovery completion and the recovery start all happen under the send lock and only while the
    /// arbiter is still Recovering, so an EB applied concurrently (e.g. from a StateChanged handler) always wins.
    /// </remarks>
    internal async Task<ControlResult> EmergencyReleaseAsync()
    {
        if (!TryContext(out _, out _, out _)) return ControlResult.NotConnected;
        ControlResult result;
        ControlArbiter a;
        VehicleProfile p;
        int e;
        CancellationTokenSource? cts = null;
        await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!TryContext(out a, out p, out e)) return ControlResult.NotConnected;
            if (a.Emergency == EmergencyBrakeState.Recovering) return ControlResult.Ok; // already releasing
            result = a.BeginEmergencyRelease();
            if (result != ControlResult.Ok) return result;

            if (a.HasRecovery)
            {
                lock (gate)
                {
                    if (!linkUp || epoch != e || a.Emergency != EmergencyBrakeState.Recovering)
                    {
                        result = ControlResult.NotConnected;
                    }
                    else
                    {
                        recoveryCts?.Cancel();
                        cts = lifetime is null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        recoveryCts = cts;
                    }
                }
            }
            else if (a.Emergency == EmergencyBrakeState.Recovering)
            {
                // No procedure: the completion writes (EB handle to running, demands zeroed, brakes released) are the release.
                var writes = a.CompleteEmergencyRelease(true);
                result = await PublishAllAsync(writes, e).ConfigureAwait(false) ? ControlResult.Ok : ControlResult.NotConnected;
            }
        }
        finally
        {
            sendLock.Release();
        }
        // Start the runner before raising events: an EB requested by a handler then cancels this very recovery.
        if (cts is not null)
        {
            var run = RunRecoveryAsync(a, p, e, cts);
            lock (gate) recovery = run;
        }
        RebuildAndRaise();
        return result;
    }

    private async Task RunRecoveryAsync(ControlArbiter a, VehicleProfile p, int e, CancellationTokenSource cts)
    {
        try
        {
            var runner = new EmergencyRecoveryRunner(time, store.GetNumber, new RecoveryWriter(this, a, p, e), p.Handles);
            var ok = await runner.RunAsync(p.Commands.EmergencyRecovery, cts.Token).ConfigureAwait(false);

            await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                bool current;
                lock (gate)
                {
                    // Not when another release took over since: Recovering is then its state, not ours.
                    current = linkUp && epoch == e && recoveryCts == cts;
                    if (recoveryCts == cts) recoveryCts = null;
                }
                // A stale completion (re-latched EB, vehicle change, link loss) is ignored by the arbiter or the epoch check.
                // A failed recovery returns the EB writes: a step may already have moved the EB handle off EB.
                if (current && a.Emergency == EmergencyBrakeState.Recovering)
                {
                    var writes = a.CompleteEmergencyRelease(ok && !cts.IsCancellationRequested);
                    await PublishAllAsync(writes, e).ConfigureAwait(false);
                }
            }
            finally
            {
                sendLock.Release();
            }
            RebuildAndRaise();
        }
        catch (Exception)
        {
            // Never surface as an unobserved task exception.
        }
        finally
        {
            lock (gate)
            {
                if (recoveryCts == cts) recoveryCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Recovery writes go through the send lock and are refused once cancelled, after a link/vehicle change, or when the
    /// arbiter is no longer Recovering (EB re-applied). Exception: writing a button's released value is always allowed
    /// (unless the epoch moved on), so a held recovery button is not left pressed; such topics are never the EB handle.
    /// </summary>
    private sealed class RecoveryWriter : IInputWriter
    {
        private readonly SimRailMqttClient client;
        private readonly ControlArbiter arbiter;
        private readonly int writeEpoch;
        private readonly HashSet<(string Topic, float Value)> buttonReleases = new();

        public RecoveryWriter(SimRailMqttClient client, ControlArbiter arbiter, VehicleProfile profile, int writeEpoch)
        {
            this.client = client;
            this.arbiter = arbiter;
            this.writeEpoch = writeEpoch;
            var handleTopics = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in profile.Handles.Values) handleTopics.Add(h.Topic);
            foreach (var step in profile.Commands.EmergencyRecovery)
            {
                var release = step switch
                {
                    PressStep s => (s.Topic, s.Released),
                    HoldUntilStep s => (s.Topic, s.Released),
                    _ => ((string, float)?)null,
                };
                if (release is { } r && !handleTopics.Contains(r.Item1)) buttonReleases.Add(r);
            }
        }

        public async Task WriteAsync(string topic, float value, CancellationToken ct)
        {
            await client.sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (!buttonReleases.Contains((topic, value)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (arbiter.Emergency != EmergencyBrakeState.Recovering)
                        throw new InvalidOperationException("emergency brake is no longer being released");
                }
                if (!await client.PublishControlAsync(topic, value, writeEpoch).ConfigureAwait(false))
                    throw new InvalidOperationException("connection or vehicle changed");
            }
            finally
            {
                client.sendLock.Release();
            }
        }
    }

    internal Task<ControlResult> DirectionAsync(TrainDirection direction)
    {
        if (!TryContext(out var a, out var p, out var e)) return Task.FromResult(ControlResult.NotConnected);
        var (r, _) = a.Direction(direction);
        if (r != ControlResult.Ok) return Task.FromResult(r);
        var map = p.Commands.Direction!;
        var press = direction switch
        {
            TrainDirection.Forward => map.Forward,
            TrainDirection.Neutral => map.Neutral,
            _ => map.Reverse,
        };
        return PressAsync(press, e);
    }

    internal Task<ControlResult> DoorsAsync(DoorSide side, bool open)
    {
        if (!TryContext(out var a, out _, out var e)) return Task.FromResult(ControlResult.NotConnected);
        var (r, press) = a.DoorPress(side, open);
        return r != ControlResult.Ok || press is null ? Task.FromResult(r) : PressAsync(press, e);
    }

    /// <summary>Writes Pressed, waits HoldMs, writes Released (the game does not reset buttons written over MQTT).</summary>
    private async Task<ControlResult> PressAsync(PressDef press, int e)
    {
        await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!await PublishAllAsync([new PendingWrite(press.Topic, press.Pressed)], e).ConfigureAwait(false))
                return ControlResult.NotConnected;
        }
        finally
        {
            sendLock.Release();
        }

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, press.HoldMs)), time, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await PublishAllAsync([new PendingWrite(press.Topic, press.Released)], e).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }
        return ControlResult.Ok;
    }

    internal void ArmStopTarget(double meters)
    {
        if (!double.IsFinite(meters) || meters < 0)
            throw new ArgumentOutOfRangeException(nameof(meters), meters, "stop distance must be a finite, non-negative number");
        lock (gate)
        {
            if (distance?.GetDistance(time.GetUtcNow()) is not { } now)
                throw new InvalidOperationException("travelled distance is unknown (no speed or odometer received yet)");
            stopTarget.Arm(meters, now.Value);
            RebuildLocked();
        }
        Raise();
    }

    internal void CancelStopTarget()
    {
        lock (gate)
        {
            stopTarget.Cancel();
            RebuildLocked();
        }
        Raise();
    }
}
