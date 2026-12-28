// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>
/// Executes a profile's emergency-brake recovery steps in order. Any timeout, write failure or cancellation
/// ends the run with false (never throws); buttons that were pressed are always written back to released.
/// </summary>
internal sealed class EmergencyRecoveryRunner(
    TimeProvider time,
    Func<string, float?> read,
    IInputWriter writer,
    IReadOnlyDictionary<string, HandleDef> handles)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    public async Task<bool> RunAsync(IReadOnlyList<RecoveryStep> steps, CancellationToken ct)
    {
        try
        {
            foreach (var step in steps)
            {
                if (!await RunStepAsync(step, ct).ConfigureAwait(false)) return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> RunStepAsync(RecoveryStep step, CancellationToken ct)
    {
        switch (step)
        {
            case SetStep s:
                if (!handles.TryGetValue(s.Handle, out var handle)) return false;
                await writer.WriteAsync(handle.Topic, s.Value, ct).ConfigureAwait(false);
                return true;
            case PressStep p:
                return await HoldAsync(p.Topic, p.Pressed, p.Released, null, p.HoldMs, ct).ConfigureAwait(false);
            case HoldUntilStep h:
                return await HoldAsync(h.Topic, h.Pressed, h.Released, h.Until, h.TimeoutMs, ct).ConfigureAwait(false);
            case WaitStep w:
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, w.Ms)), time, ct).ConfigureAwait(false);
                return true;
            case WaitUntilStep wu:
                return await PollAsync(wu.Until, wu.TimeoutMs, ct).ConfigureAwait(false);
            default:
                return false;
        }
    }

    // Press, then wait HoldMs (until == null) or poll until the condition holds; always release afterwards.
    private async Task<bool> HoldAsync(string topic, float pressed, float released, Condition? until, int ms, CancellationToken ct)
    {
        var ok = false;
        try
        {
            // Inside the try: a press that failed (or was cancelled) may still have reached the game, so release anyway.
            await writer.WriteAsync(topic, pressed, ct).ConfigureAwait(false);
            if (until is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, ms)), time, ct).ConfigureAwait(false);
                ok = true;
            }
            else
            {
                ok = await PollAsync(until, ms, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // The release must go out even when cancelled; a failing release is swallowed here and reported below.
            try
            {
                await writer.WriteAsync(topic, released, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                ok = false;
            }
        }
        return ok;
    }

    private async Task<bool> PollAsync(Condition until, int timeoutMs, CancellationToken ct)
    {
        var start = time.GetTimestamp();
        var timeout = TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs));
        while (true)
        {
            if (IsMet(until)) return true;
            var remaining = timeout - time.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, time, ct).ConfigureAwait(false);
        }
    }

    private bool IsMet(Condition c)
    {
        if (read(c.Topic) is not { } v) return false; // unknown is never satisfied
        return c.Op switch
        {
            ConditionOp.Eq => v == c.Value,
            ConditionOp.Gte => v >= c.Value,
            ConditionOp.Lte => v <= c.Value,
            _ => false,
        };
    }
}
