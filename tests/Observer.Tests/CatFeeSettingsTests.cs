using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Observer.Desktop;

namespace Observer.Tests;

public sealed class CatFeeSettingsTests
{
    [Fact]
    public void EarlierKeysAndDisabledSettingsSurviveReopen()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("ObserverCatFeeSettings");
        try
        {
            void Legacy(string name, string fields) => File.WriteAllBytes(Path.Combine(dir.FullName, name),
                ProtectedData.Protect(Encoding.UTF8.GetBytes(fields), null, DataProtectionScope.CurrentUser));
            Legacy("catfee-direct.dpapi", "old-key\nold-secret");
            Legacy("catfee-seamless.dpapi", "https://settings-test.catfee.vip\nnode-old");
            var account = new CatFeeCredential(dir.FullName);
            var node = new CatFeeNodeCredential(dir.FullName);
            Assert.Equal(CatFeeCredentials.Review("old-key", "old-secret"), account.Read());
            Assert.Equal(CatFeeNodeSettings.Review("settings-test.catfee.vip", "node-old"), node.Read());

            var edited = CatFeeCredentials.Review("changed-key", "old-secret", false);
            var editedNode = CatFeeNodeSettings.Review("settings-test.catfee.vip/wallet/getblock", "new-node-key", false);
            account.Save(edited);
            node.Save(editedNode);
            var reopened = new CatFeeCredential(dir.FullName);
            Assert.Equal(edited, reopened.ReadSaved());
            Assert.Throws<RentalIssue>(() => reopened.Read());
            Assert.Equal(editedNode, new CatFeeNodeCredential(dir.FullName).Read());
            reopened.Save(edited with { Enabled = true });
            Assert.Equal(edited.Key, new CatFeeCredential(dir.FullName).Read().Key);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    public async Task NodeTestOnlyReadsABlockHeader(HttpStatusCode status, bool malformed)
    {
        var handler = new ProbeHandler(status, malformed);
        using var http = new HttpClient(handler);
        var api = new CatFeeApi(http);
        var settings = CatFeeNodeSettings.Review("probe-fixture.catfee.vip", "node-test-key", false);
        if (status == HttpStatusCode.OK && !malformed)
            Assert.Equal(4567, await api.ReadNodeHeightAsync(settings, default));
        else
            await Assert.ThrowsAsync<RentalIssue>(() => api.ReadNodeHeightAsync(settings, default));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class ProbeHandler(HttpStatusCode status, bool malformed) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://probe-fixture.catfee.vip/wallet/getblock", request.RequestUri!.AbsoluteUri);
            Assert.Equal("node-test-key", Assert.Single(request.Headers.GetValues("CF-NODE-KEY")));
            Assert.False(request.Headers.Contains("CF-ACCESS-KEY"));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            Assert.False(body.GetProperty("detail").GetBoolean());
            return new HttpResponseMessage(status) { Content = JsonContent.Create(new
            {
                blockID = new string('a', 64), block_header = new { raw_data = new { number = 4567 } }, success = !malformed
            }) };
        }
    }
}
