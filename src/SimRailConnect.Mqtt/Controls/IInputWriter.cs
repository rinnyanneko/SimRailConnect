// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Threading;
using System.Threading.Tasks;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>Writes a value to an input topic.</summary>
internal interface IInputWriter
{
    Task WriteAsync(string topic, float value, CancellationToken ct);
}
