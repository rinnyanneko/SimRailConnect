// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Tests;

public class EmergencyRecoveryRunnerTests
{
    private const string Button = "physics_input_test/unlock_brake_pipe";
    private const string Lamp = "physics_output_test/brakepipelocked";

    private sealed class RecordingWriter : IInputWriter
    {
        public List<(string Topic, float Value)> Writes { get; } = new();
        public int FailOnCall { get; set; } = -1;

        public Task WriteAsync(string topic, float value, CancellationToken ct)
        {
            lock (Writes)
            {
                Writes.Add((topic, value));
                if (Writes.Count == FailOnCall) throw new InvalidOperationException("transport down");
            }
            return Task.CompletedTask;
        }

        public float[] Values() { lock (Writes) return Writes.Select(w => w.Value).ToArray(); }
    }

    private readonly FakeTimeProvider time = new();
    private readonly RecordingWriter writer = new();
    private readonly Dictionary<string, float?> values = new();

    private EmergencyRecoveryRunner Create() => new(
        time,
        t => values.TryGetValue(t, out var v) ? v : null,
        writer,
        new Dictionary<string, HandleDef> { ["brake"] = new("physics_input_test/brake", 0f) });

    // Drives fake time in 50 ms steps until the task completes, calling onTick with elapsed ms before each step.
    private async Task<T> Drive<T>(Task<T> task, Action<int>? onTick = null, int maxMs = 20000)
    {
        var elapsed = 0;
        while (!task.IsCompleted && elapsed <= maxMs)
        {
            onTick?.Invoke(elapsed);
            await Task.Delay(5);
            time.Advance(TimeSpan.FromMilliseconds(50));
            elapsed += 50;
        }
        return await task;
    }

    [Fact]
    public async Task Set_WritesHandleTopic()
    {
        var ok = await Create().RunAsync([new SetStep("brake", 0.5f)], CancellationToken.None);
        Assert.True(ok);
        Assert.Equal([("physics_input_test/brake", 0.5f)], writer.Writes);
    }

    [Fact]
    public async Task Press_WritesPressedThenReleasedAfterHold()
    {
        var task = Create().RunAsync([new PressStep(Button, 1f, 0f, 500)], CancellationToken.None);
        await Task.Delay(50);
        Assert.Equal([1f], writer.Values());
        time.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(30);
        Assert.Equal([1f], writer.Values());
        Assert.True(await Drive(task));
        Assert.Equal([1f, 0f], writer.Values());
    }

    [Fact]
    public async Task HoldUntil_ReleasesWhenConditionMet()
    {
        values[Lamp] = 1f;
        var step = new HoldUntilStep(Button, 1f, 0f, new Condition(Lamp, ConditionOp.Eq, 0f), 5000);
        var ok = await Drive(Create().RunAsync([step], CancellationToken.None), ms => { if (ms >= 2000) values[Lamp] = 0f; });
        Assert.True(ok);
        Assert.Equal([1f, 0f], writer.Values());
    }

    [Fact]
    public async Task HoldUntil_TimeoutReleasesAndFails()
    {
        values[Lamp] = 1f;
        var step = new HoldUntilStep(Button, 1f, 0f, new Condition(Lamp, ConditionOp.Eq, 0f), 3000);
        var ok = await Drive(Create().RunAsync([step], CancellationToken.None));
        Assert.False(ok);
        Assert.Equal(0f, writer.Values()[^1]);
    }

    [Fact]
    public async Task WaitUntil_MissingTopicTimesOut()
    {
        var ok = await Drive(Create().RunAsync([new WaitUntilStep(new Condition(Lamp, ConditionOp.Eq, 0f), 1000)], CancellationToken.None));
        Assert.False(ok);
    }

    [Fact]
    public async Task WaitUntil_ConditionMet_Succeeds()
    {
        values[Lamp] = 3f;
        var ok = await Drive(
            Create().RunAsync([new WaitStep(100), new WaitUntilStep(new Condition(Lamp, ConditionOp.Lte, 1f), 1000)], CancellationToken.None),
            ms => { if (ms >= 300) values[Lamp] = 1f; });
        Assert.True(ok);
    }

    [Fact]
    public async Task HoldUntil_TransportFailure_EndsWithoutThrow()
    {
        writer.FailOnCall = 2;
        values[Lamp] = 0f;
        var step = new HoldUntilStep(Button, 1f, 0f, new Condition(Lamp, ConditionOp.Eq, 0f), 3000);
        var ok = await Drive(Create().RunAsync([step], CancellationToken.None));
        Assert.False(ok);
    }

    [Fact]
    public async Task PressWriteFails_StillSendsRelease()
    {
        // Item 13: the press may have reached the broker before the write failed; always try to release.
        writer.FailOnCall = 1;
        var ok = await Drive(Create().RunAsync([new PressStep(Button, 1f, 0f, 500)], CancellationToken.None));
        Assert.False(ok);
        Assert.Equal([1f, 0f], writer.Values());
    }

    [Fact]
    public async Task Cancelled_ReturnsFalse_AndReleasesButton()
    {
        using var cts = new CancellationTokenSource();
        var task = Create().RunAsync([new PressStep(Button, 1f, 0f, 5000)], cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        Assert.False(await Drive(task));
        Assert.Equal([1f, 0f], writer.Values());
    }
}
