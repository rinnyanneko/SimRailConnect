// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

namespace SimRailConnect.Mqtt.Tests;

public class SmokeTests
{
    [Fact]
    public void Assembly_Loads()
    {
        Assert.Equal("SimRailConnect.Mqtt", typeof(SimRailConnect.Mqtt.SimRailMqttOptions).Assembly.GetName().Name);
    }
}
