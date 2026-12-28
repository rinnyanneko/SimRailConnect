// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.Tests;

public class PayloadCodecTests
{
    [Fact]
    public void Decode_Float()
    {
        var v = PayloadCodec.Decode(Convert.FromHexString("010000f042"));
        Assert.NotNull(v);
        Assert.Equal(120f, v!.Value.Number);
        Assert.Null(v.Value.Text);

        var w = PayloadCodec.Decode(Convert.FromHexString("011573c23b"));
        Assert.NotNull(w);
        Assert.InRange(w!.Value.Number!.Value, 0.005934129f - 1e-9f, 0.005934129f + 1e-9f);
    }

    [Fact]
    public void Decode_String()
    {
        var v = PayloadCodec.Decode(Convert.FromHexString("02313633"));
        Assert.NotNull(v);
        Assert.Equal("163", v!.Value.Text);
        Assert.Null(v.Value.Number);
    }

    [Fact]
    public void Decode_RejectsMalformed()
    {
        Assert.Null(PayloadCodec.Decode(new byte[] { }));
        Assert.Null(PayloadCodec.Decode(new byte[] { 0x01 }));
        Assert.Null(PayloadCodec.Decode(new byte[] { 0x01, 0, 0, 0 }));
        Assert.Null(PayloadCodec.Decode(new byte[] { 0x01, 0, 0, 0, 0, 0 }));
        Assert.Null(PayloadCodec.Decode(new byte[] { 0x03, 1, 2 }));
        Assert.Null(PayloadCodec.Decode(WithType(float.NaN)));
        Assert.Null(PayloadCodec.Decode(WithType(float.PositiveInfinity)));
    }

    [Fact]
    public void EncodeFloat_IsRawLittleEndian()
    {
        var b = PayloadCodec.EncodeFloat(1f);
        Assert.Equal(4, b.Length);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x80, 0x3F }, b);
    }

    private static byte[] WithType(float f)
    {
        var raw = BitConverter.GetBytes(f);
        if (!BitConverter.IsLittleEndian) Array.Reverse(raw);
        var r = new byte[5];
        r[0] = 0x01;
        raw.CopyTo(r, 1);
        return r;
    }
}
