// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Globalization;
using System.Linq;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.Tests;

public class CatalogParserTests
{
    private static string LoadCatalogJson() => Fixtures.LoadCatalogJson("cd163-midsession.jsonl");

    [Fact]
    public void Parse_ReadsSections()
    {
        var catalog = CatalogParser.Parse(LoadCatalogJson());
        Assert.NotNull(catalog);
        Assert.Equal(129, catalog.Inputs.Count);
        Assert.Equal(81, catalog.Outputs.Count);
        Assert.True(catalog.HasInputs);
        var bf = catalog.Outputs.Concat(catalog.Inputs).First(e => e.Topic == "trainset/braking_factor");
        Assert.Equal(52.38095f, bf.CurrentValue!.Value, 3);
    }

    [Fact]
    public void Parse_EmptyValueIsNull()
    {
        var catalog = CatalogParser.Parse(LoadCatalogJson())!;
        var e = catalog.Outputs.Concat(catalog.Inputs).First(x => x.Topic == "trainset/next_crossing_signal_distance");
        Assert.Null(e.CurrentValue);
        Assert.Equal("", e.RawValue);
    }

    [Fact]
    public void Parse_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            // The game sends float.MaxValue as "no distant signal ahead".
            const string farJson = "{\"Outputs\":[{\"Topic\":\"trainset/next_distant_signal_distance\",\"Type\":\"float\",\"CurrentValue\":\"3.402823E+38\"}]}";
            var far = Assert.Single(CatalogParser.Parse(farJson)!.Outputs);
            Assert.Equal(3.402823E+38f, far.CurrentValue!.Value, 1e33f);
            var catalog = CatalogParser.Parse(LoadCatalogJson())!;
            var all = catalog.Outputs.Concat(catalog.Inputs).ToList();
            var bf = all.First(e => e.Topic == "trainset/braking_factor");
            Assert.Equal(52.38095f, bf.CurrentValue!.Value, 3);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e39")]
    public void Parse_NonFiniteValueIsNull(string raw)
    {
        var json = "{\"Inputs\":[{\"Topic\":\"physics_input_test/x\",\"Type\":\"float\",\"CurrentValue\":\"" + raw + "\"}]}";
        var e = Assert.Single(CatalogParser.Parse(json)!.Inputs);
        Assert.Null(e.CurrentValue);
        Assert.Equal(raw, e.RawValue);
    }

    [Fact]
    public void Parse_InvalidJsonReturnsNull()
    {
        Assert.Null(CatalogParser.Parse("{not json"));
    }
}
