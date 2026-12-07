using BetterConnection.Transport;
using Xunit;

namespace BetterConnection.M0.Tests;

public sealed class LanEndpointTests
{
    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 25565)]
    [InlineData(" 10.8.0.3:33817 ", "10.8.0.3", 33817)]
    [InlineData("friends-room.local:65535", "friends-room.local", 65535)]
    public void ParsesAdvertisedAddressAndPort(string input, string address, ushort port)
    {
        Assert.True(LanEndpoint.TryParse(input, out var actualAddress, out var actualPort));
        Assert.Equal(address, actualAddress);
        Assert.Equal(port, actualPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("256.1.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("127.0.0.1:0")]
    [InlineData("server:65536")]
    [InlineData("https://server:33771")]
    public void RejectsUnusableAddresses(string input) => Assert.False(LanEndpoint.TryParse(input, out _, out _));

    [Theory]
    [InlineData(null, "0.0.0.0")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    public void ResolvesOnlyLocalBindAddresses(string? requested, string expected)
    {
        Assert.True(LanEndpoint.TryResolveBindAddress(requested, new[] { "192.168.1.20" }, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("192.168.1.21")]
    [InlineData("host.example")]
    [InlineData("::1")]
    public void RejectsBindAddressesOutsideTheHost(string requested) =>
        Assert.False(LanEndpoint.TryResolveBindAddress(requested, new[] { "192.168.1.20", "::1" }, out _));
}
