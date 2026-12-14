using OpenVersus.Hooks;
using OpenVersus.Net;

namespace OpenVersus.Tests;

public class GameExitHookTests
{
    [SkippableFact]
    public void ThePatternFindsRequestExitOnceInSteamsBuild()
    {
        byte[] mapped = FinalBuild.Mapped();
        int at = FinalBuild.Single(mapped, GameExitHook.Pattern);
        Assert.Equal(0x02BCD0A0, at);
        // sub rsp, 0x28; test cl, cl; je +0x17: the function's own start, not a site inside another.
        Assert.Equal(new byte[] { 0x48, 0x83, 0xEC, 0x28, 0x84, 0xC9, 0x74, 0x17 }, mapped.AsSpan(at, 8).ToArray());
        // The non-forced branch ends in PostQuitMessage: an indirect jmp through the import table, after the reason's lea and two calls.
        Assert.Equal(new byte[] { 0x48, 0xFF, 0x25 }, mapped.AsSpan(at + 0x3D, 3).ToArray());
    }

    [Fact]
    public void WithoutTheFunctionARequestSaysSoAndReturnsFalse()
    {
        var log = new ListLogger();
        Assert.False(GameExitHook.Request(log));
        Assert.Contains(log.Lines, l => l.Contains("not resolved"));
    }

    [Fact]
    public void AQuitIsReportedAsOnePostAndTheAnswerIsOnlyLogged()
    {
        var http = new Posts(new HttpResult(true, 200, "{\"counted\":true,\"count\":1}"u8.ToArray(), null));
        var log = new ListLogger();

        Assert.True(GameExitHook.Report(http, "http://ovs.test/ovs/quit", forced: false, log));

        var (url, type, body, timeout) = Assert.Single(http.Sent);
        Assert.Equal(("http://ovs.test/ovs/quit", "application/json", "{\"forced\":false}", GameExitHook.ReportTimeout), (url, type, body, timeout));
        Assert.Contains(log.Lines, l => l.Contains("reported to the server") && l.Contains("counted"));

        Assert.False(GameExitHook.Report(new Posts(), "http://ovs.test/ovs/quit", forced: true, log));
        Assert.Contains(log.Lines, l => l.Contains("(forced)") && l.Contains("did not land"));
    }

    [Fact]
    public void TheNodeIsToldForTheGamesOwnExitAndBeforeTheReport()
    {
        var events = new List<string>();
        var http = new Posts(new HttpResult(true, 200, "{}"u8.ToArray(), null)) { Events = events };
        var log = new ListLogger();
        TimeSpan? waited = null;

        GameExitHook.BeforeExit(forced: false, own: false, t =>
        {
            waited = t;
            events.Add("node");
            return true;
        }, http, "http://ovs.test/ovs/quit", log);

        Assert.Equal(["node", "report"], events);
        Assert.Equal(GameExitHook.NodeQuitTimeout, waited);
        Assert.Equal(TimeSpan.FromMilliseconds(300), GameExitHook.NodeQuitTimeout);
        Assert.Single(log.Lines, l => l.Contains("[Exit]") && l.Contains("rollback node") && l.Contains("answered"));
    }

    [Fact]
    public void TheModsOwnExitTellsNeitherTheNodeNorTheServer()
    {
        var events = new List<string>();
        var http = new Posts() { Events = events };

        GameExitHook.BeforeExit(forced: false, own: true, _ =>
        {
            events.Add("node");
            return true;
        }, http, "http://ovs.test/ovs/quit", new ListLogger());

        Assert.Empty(events);
    }

    [Fact]
    public void ANodeThatDoesNotAnswerOrThrowsDoesNotStopTheExit()
    {
        var events = new List<string>();
        var http = new Posts(new HttpResult(true, 200, "{}"u8.ToArray(), null), new HttpResult(true, 200, "{}"u8.ToArray(), null)) { Events = events };
        var log = new ListLogger();

        // False at once: the node could not be told at all.
        GameExitHook.BeforeExit(forced: true, own: false, _ => false, http, "http://ovs.test/ovs/quit", log);
        Assert.Contains(log.Lines, l => l.Contains("[Exit]") && l.Contains("could not be told"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("did not answer"));

        // False after the whole wait: told, and silent.
        GameExitHook.BeforeExit(forced: true, own: false, t =>
        {
            Thread.Sleep(t);
            return false;
        }, http, "http://ovs.test/ovs/quit", log);
        Assert.Contains(log.Lines, l => l.Contains("[Exit]") && l.Contains("did not answer") && l.Contains("300 ms"));

        GameExitHook.BeforeExit(forced: true, own: false, _ => throw new InvalidOperationException("no socket"), http, "http://ovs.test/ovs/quit", log);
        Assert.Contains(log.Lines, l => l.Contains("[Exit]") && l.Contains("no socket"));

        // Without a node to tell, the report still goes.
        GameExitHook.BeforeExit(forced: true, own: false, null, http, "http://ovs.test/ovs/quit", log);
        Assert.Contains(log.Lines, l => l.Contains("[Exit] No rollback node"));

        Assert.Equal(["report", "report", "report", "report"], events);
    }

    private sealed class Posts(params HttpResult[] results) : IHttpTransport
    {
        private int _next;

        public List<string>? Events { get; init; }

        public List<(string Url, string Type, string Body, TimeSpan Timeout)> Sent { get; } = [];

        public HttpResult Get(Uri url, TimeSpan timeout) => throw new NotSupportedException();

        public HttpResult Post(Uri url, string contentType, ReadOnlySpan<byte> body, TimeSpan timeout)
        {
            Sent.Add((url.ToString(), contentType, System.Text.Encoding.UTF8.GetString(body), timeout));
            Events?.Add("report");
            return _next < results.Length ? results[_next++] : HttpResult.Failed("no response");
        }
    }

    [Fact]
    public void TheStatusLineNamesIt()
    {
        Assert.Contains("gameExit=True", new HookStatus { GameExit = true }.ToString());
    }
}
