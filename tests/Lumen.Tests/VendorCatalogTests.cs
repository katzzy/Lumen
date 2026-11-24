using Lumen.Models;
using Lumen.Services;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// Vendor detection after the pattern clean-up (VC-01): every vendor still detects
/// from a real banner, the merged patterns still match, and unknown text stays
/// unknown.
/// </summary>
public sealed class VendorCatalogTests
{
    [Theory]
    [InlineData("cisco", "Cisco IOS Software, C2960 Software (C2960-LANBASEK9-M), Version 15.0(2)SE11")]
    [InlineData("h3c", "H3C Comware Software, Version 7.1.070, Release 3506P02")]
    [InlineData("huawei", "Huawei Versatile Routing Platform Software VRP (R) software")]
    [InlineData("zte", "ZTE Corporation ZXR10 5950-52TS")]
    [InlineData("ruijie", "Ruijie Networks RGOS 11.4(1)B70")]
    [InlineData("maipu", "Maipu MyPower S4128E")]
    [InlineData("tplink", "TP-Link JetStream T2600G-28TS")]
    [InlineData("juniper", "Juniper Networks, Inc. junos 21.4R3")]
    [InlineData("arista", "Arista Networks EOS Software 4.29.2F")]
    [InlineData("aruba", "ArubaOS-CX 10.10.1000")]
    [InlineData("dell", "Dell EMC Networking OS10 Enterprise")]
    [InlineData("extreme", "ExtremeXOS 31.7.1.100")]
    [InlineData("mikrotik", "MikroTik RouterOS 7.16")]
    public void Banner_Detects_Its_Vendor(string expectedId, string banner)
    {
        var vendor = VendorCatalog.Detect(banner);
        Assert.NotNull(vendor);
        Assert.Equal(expectedId, vendor!.Id);
    }

    [Theory]
    [InlineData("JUNOS")]
    [InlineData("junos")]
    [InlineData("Junos")]
    public void Merged_Junos_Pattern_Still_Matches(string banner)
    {
        Assert.Equal("juniper", VendorCatalog.Detect(banner)?.Id);
    }

    [Fact]
    public void Merged_Aruba_And_Ruijie_Patterns_Still_Match()
    {
        Assert.Equal("aruba", VendorCatalog.Detect("ArubaOS 8.10")?.Id);
        Assert.Equal("aruba", VendorCatalog.Detect("Aruba 2930M")?.Id);
        Assert.Equal("ruijie", VendorCatalog.Detect("Ruijie Networks")?.Id);
        Assert.Equal("ruijie", VendorCatalog.Detect("Ruijie RG-S5750")?.Id);
    }

    [Fact]
    public void Unknown_Or_Empty_Text_Is_Not_Detected()
    {
        Assert.Null(VendorCatalog.Detect(""));
        Assert.Null(VendorCatalog.Detect("   "));
        Assert.Null(VendorCatalog.Detect(null!));
        Assert.Null(VendorCatalog.Detect("U-Boot 2019.04 (Nov 24 2026 - 10:00:00)"));
    }

    [Fact]
    public void Compiled_Patterns_Match_The_Declared_Patterns()
    {
        foreach (var vendor in VendorCatalog.All)
        {
            Assert.Equal(vendor.DetectPatterns.Count, vendor.CompiledDetectPatterns.Count);
        }
    }

    [Fact]
    public void Find_And_IsAuto_Resolve_Ids()
    {
        Assert.True(VendorCatalog.IsAuto(null));
        Assert.True(VendorCatalog.IsAuto(""));
        Assert.True(VendorCatalog.IsAuto("AUTO"));
        Assert.False(VendorCatalog.IsAuto("cisco"));

        Assert.Equal("auto", VendorCatalog.Find(null).Id);
        Assert.Equal("auto", VendorCatalog.Find("nope").Id);
        Assert.Equal("cisco", VendorCatalog.Find("CISCO").Id);
        Assert.Equal("mikrotik", VendorCatalog.Find("MikroTik").Id);
        Assert.Equal(115200, VendorCatalog.Find("mikrotik").DefaultBaud);
        Assert.Equal("generic", VendorCatalog.Find("generic").Id);
    }

    [Fact]
    public void Catalog_Has_Expected_Shape()
    {
        Assert.Equal(15, VendorCatalog.All.Count);
        Assert.Equal("auto", VendorCatalog.All[0].Id);
        Assert.All(
            VendorCatalog.All.Where(v => v.Id is not ("auto" or "generic")),
            vendor => Assert.NotEmpty(vendor.CompiledDetectPatterns));
    }
}
