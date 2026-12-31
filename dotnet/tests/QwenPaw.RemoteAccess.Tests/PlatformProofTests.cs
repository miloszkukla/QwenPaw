using System.Buffers.Text;
using System.Text.Json;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class PlatformProofTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);

    [Fact]
    public void Ed25519ProofAndJwkMatchUpstreamPythonVector()
    {
        // Generated with remote_access/identity.py using bytes(range(32)) and this fixed proof ID.
        byte[] seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var key = PlatformProof.PublicJwk(seed);
        Assert.Equal("Ed25519", key["crv"]);
        Assert.Equal("OKP", key["kty"]);
        Assert.Equal("A6EHv_POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg", key["x"]);
        Assert.Equal("1IG2tMH7J2wbJZnOf8LJzQitKf7LMvoAElsuDMVM54Y", PlatformProof.Thumbprint(seed));
        var target = new Uri("HTTPS://PLATFORM.EXAMPLE:443/v1/%7Euser/sign?query=discard");
        string proof = PlatformProof.Create(seed, "post", target, "synthetic/令牌+test", "n+1/2|é|😀|\\uFACE", Now,
            Guid.Parse("5a39a3f2-e30c-4908-bcd0-a86fb7a34d12"));
        Assert.Equal(
            "eyJhbGciOiJFZERTQSIsImp3ayI6eyJjcnYiOiJFZDI1NTE5Iiwia3R5IjoiT0tQIiwieCI6IkE2RUh2" +
            "X1BPRUw0ZGNOMFk1MHZBbVdmazFqQ2JwUTFmSGR5R1pCSlZNYmcifSwidHlwIjoiZHBvcCtqd3QifQ." +
            "eyJhdGgiOiJNbkFjX0thX1E4REJXT0JWMm5sM01oa1cwTlJZNFZid1RXMGdTb1BsaDdzIiwiaHRtIjoi" +
            "UE9TVCIsImh0dSI6Imh0dHBzOi8vcGxhdGZvcm0uZXhhbXBsZS92MS8lN0V1c2VyL3NpZ24iLCJpYXQi" +
            "OjE4MDAwMDAwMDAsImp0aSI6IjVhMzlhM2YyLWUzMGMtNDkwOC1iY2QwLWE4NmZiN2EzNGQxMiIsIm5v" +
            "bmNlIjoibisxLzJ8XHUwMGU5fFx1ZDgzZFx1ZGUwMHxcXHVGQUNFIn0.P0HqHvruXgpest78YPt2LYaU" +
            "0o0x2YKTiICsyOAylgzofdKF_Zwgxr41njN-z8D9-8VQzjfyYPxNVCm61eb4CQ", proof);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => (byte)i), seed);
    }

    [Theory]
    [InlineData("wss://RELAY.example:443?ticket=ignore", "wss://relay.example/")]
    [InlineData("ws://[::1]:8080/node?ticket=ignore", "ws://[::1]:8080/node")]
    [InlineData("http://LOCALHOST:80/path", "http://localhost/path")]
    [InlineData("https://example.test:444/a%2Fb", "https://example.test:444/a%2Fb")]
    public void CanonicalProofTargetsOmitQueriesAndEachProofHasANewId(string target, string expected)
    {
        byte[] seed = new byte[32];
        Guid Issue()
        {
            string proof = PlatformProof.Create(seed, "get", new Uri(target), "sample-token", "nonce", Now);
            using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(proof.Split('.')[1]));
            Assert.Equal(expected, claims.RootElement.GetProperty("htu").GetString());
            Assert.Equal("GET", claims.RootElement.GetProperty("htm").GetString());
            Assert.Equal("nonce", claims.RootElement.GetProperty("nonce").GetString());
            Assert.Equal(Now.ToUnixTimeSeconds(), claims.RootElement.GetProperty("iat").GetInt64());
            Assert.DoesNotContain("sample-token", claims.RootElement.GetRawText());
            return claims.RootElement.GetProperty("jti").GetGuid();
        }
        Assert.NotEqual(Issue(), Issue());
    }

    [Fact]
    public void InvalidSeedsAndTargetsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => PlatformProof.PublicJwk(new byte[31]));
        Assert.Throws<ArgumentException>(() => PlatformProof.Thumbprint(new byte[33]));
        foreach (var target in new[] { "https://user@example.test/", "wss://relay.test/#fragment", "file:///test" })
            Assert.Throws<ArgumentException>(() =>
                PlatformProof.Create(new byte[32], "GET", new Uri(target), "sample", "nonce", Now));
    }
}
