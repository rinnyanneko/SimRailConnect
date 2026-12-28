// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Buffers.Binary;
using System.Text;

namespace SimRailConnect.Mqtt.Protocol;

public static class PayloadCodec
{
    private const byte TypeFloat = 0x01;
    private const byte TypeString = 0x02;

    /// <summary>Decodes a broker payload; returns null if malformed.</summary>
    public static TopicValue? Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        switch (payload[0])
        {
            case TypeFloat:
                if (payload.Length != 5)
                {
                    return null;
                }

                var f = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(1));
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    return null;
                }

                return new TopicValue(f, null);
            case TypeString:
                try
                {
                    var text = new UTF8Encoding(false, true).GetString(payload.Slice(1));
                    return new TopicValue(null, text);
                }
                catch (ArgumentException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    /// <summary>Encodes a raw 4-byte little-endian float (no type byte).</summary>
    public static byte[] EncodeFloat(float value)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buffer, value);
        return buffer;
    }
}
