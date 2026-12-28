// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

namespace SimRailConnect.Mqtt.Protocol;

/// <summary>A decoded topic value: exactly one of Number or Text is non-null.</summary>
public readonly record struct TopicValue(float? Number, string? Text);
