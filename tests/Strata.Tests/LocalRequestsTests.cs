using Strata.Host.Api;

namespace Strata.Tests;

/// <summary>Which requests the API takes for its own user's, and which for a web page's.</summary>
public sealed class LocalRequestsTests
{
    [Theory]
    [InlineData("localhost", "")]
    [InlineData("LOCALHOST", "")]
    [InlineData("127.0.0.1", "")]
    [InlineData("[::1]", "")]
    [InlineData("localhost", "http://localhost:5177")]
    [InlineData("localhost", "http://localhost:4200")] // ng serve, through its proxy
    [InlineData("[::1]", "http://[::1]:5177")]
    public void ThisMachineIsAnswered(string host, string origin)
        => Assert.True(LocalRequests.IsLocal(host, origin));

    [Theory]
    [InlineData("evil.example", "")] // its name pointed at 127.0.0.1
    [InlineData("localhost.evil.example", "")]
    [InlineData("192.168.1.20", "")]
    [InlineData("", "")]
    [InlineData("localhost", "https://evil.example")]
    [InlineData("localhost", "null")] // a sandboxed frame or a file
    public void AnybodyElseIsNot(string host, string origin)
        => Assert.False(LocalRequests.IsLocal(host, origin));
}
