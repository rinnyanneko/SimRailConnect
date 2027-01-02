// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

namespace SimRailConnect.Mqtt.Controls;

/// <summary>A value waiting to be written to a topic.</summary>
internal readonly record struct PendingWrite(string Topic, float Value);
