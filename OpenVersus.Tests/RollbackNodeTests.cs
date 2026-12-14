using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OpenVersus.P2P;

namespace OpenVersus.Tests;

public class RollbackNodeTests
{
    private const string Mod = @"C:\Game\plugins\OpenVersus";
    private const string System32 = @"C:\windows\system32";
    private static readonly string WindowsExe = NodeFiles.WindowsPath(Mod);
    private static readonly string LinuxExe = NodeFiles.LinuxPath(Mod);

    private static Func<string, bool> Files(params string[] present) => path => present.Contains(path);
    private static readonly NodeOptions Options = new(0, Path.Combine(Mod, "node", "port-4242.txt"), 0xDEADBEEF, 10, "https://prod.openversus.org/");
    private static string Unix(string windows) => "/home/deck/game/plugins/OpenVersus/" + windows[(Mod.Length + 1)..].Replace('\\', '/');

    [Theory]
    [InlineData("p2p.openversus.org", 41235UL, "p2p.openversus.org:41235")]
    [InlineData("  p2p.openversus.org  ", 5000UL, "p2p.openversus.org:5000")]
    [InlineData("203.0.113.9", 1UL, "203.0.113.9:1")]
    [InlineData("203.0.113.9", 65535UL, "203.0.113.9:65535")]
    [InlineData("p2p.openversus.org", 0UL, "p2p.openversus.org:41235")]
    [InlineData("p2p.openversus.org", 65536UL, "p2p.openversus.org:41235")]
    [InlineData("p2p.openversus.org", ulong.MaxValue, "p2p.openversus.org:41235")]
    [InlineData("", 41235UL, "")]
    [InlineData("   ", 0UL, "")]
    [InlineData(null, 70000UL, "")]
    public void TheRegistryHostAndPortBecomeTheNodesRendezvous_AnUnusablePortFallsBackToTheDefault(string? host, ulong port, string expected) =>
        Assert.Equal(expected, RendezvousAddress.Normalize(host, port));

    [Theory]
    [InlineData("p2p.openversus.org:41235")]
    [InlineData(":41235")]
    [InlineData("p2p.open versus.org")]
    [InlineData("p2p.openversus.org\"")]
    public void AHostTheNodeCannotTakeIsRefused(string host) => Assert.Null(RendezvousAddress.Normalize(host, 41235));

    [Fact]
    public void TheRegistryPortRowDefaultsToTheRendezvousPort_AndAnUnparseableValueReadsAsIt()
    {
        Assert.Equal("41235", OpenVersus.Config.Settings.Rows.P2PRegistryPort.Default);
        var s = OpenVersus.Config.Settings.FromValues(new Dictionary<OpenVersus.Config.SettingDef, string> { [OpenVersus.Config.Settings.Rows.P2PRegistryPort] = "forty" });
        Assert.Equal(41235UL, s.P2PRegistryPort);
    }

    [Fact]
    public void TheRendezvousIsPassedOnlyWhenThereIsOne()
    {
        Assert.DoesNotContain("--rendezvous", Options.Arguments("/p"));
        Assert.EndsWith(" --rendezvous \"p2p.openversus.org:41235\"", (Options with { Rendezvous = "p2p.openversus.org:41235" }).Arguments("/p"));
        Assert.Null(NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options with { Rendezvous = "a\"b:1" }, Files(WindowsExe), _ => null, System32, out string why));
        Assert.Contains("quote", why);
    }

    [Fact]
    public void TheLogFileIsPassedOnlyWhenThereIsOne_AndAnOtherPathCanStandInForIt()
    {
        var logged = Options with { LogFile = Path.Combine(Mod, "logs", "RollbackNode.log") };
        Assert.DoesNotContain("--log-file", Options.Arguments("/p"));
        Assert.EndsWith($" --log-file \"{logged.LogFile}\"", logged.Arguments("/p"));
        Assert.EndsWith(" --log-file \"/l\"", logged.Arguments("/p", "/l"));
        Assert.DoesNotContain("--log-file", logged.Arguments("/p", ""));
        Assert.Null(NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options with { LogFile = "C:\\odd\\\"\\RollbackNode.log" }, Files(WindowsExe), _ => null, System32, out string why));
        Assert.Contains("quote", why);
    }

    [Fact]
    public void TheLogFileReachesEitherNodeAsAPathItsSystemReads()
    {
        var logged = Options with { LogFile = Path.Combine(Mod, "logs", "RollbackNode.log") };
        var windows = NodeLaunch.Plan(Mod, underWine: false, onMac: false, logged, Files(WindowsExe), _ => null, System32, out string why);
        Assert.NotNull(windows);
        Assert.Equal("", why);
        Assert.EndsWith($" --log-file \"{logged.LogFile}\"", windows.Arguments);

        var linux = NodeLaunch.Plan(Mod, underWine: true, onMac: false, logged, Files(WindowsExe, LinuxExe), Unix, System32, out why);
        Assert.NotNull(linux);
        Assert.Equal("", why);
        Assert.EndsWith(" --log-file \"/home/deck/game/plugins/OpenVersus/logs/RollbackNode.log\"", linux.Arguments);

        // Wine converts the node and its port file but not the log file: still the Linux node, without the option.
        linux = NodeLaunch.Plan(Mod, underWine: true, onMac: false, logged, Files(WindowsExe, LinuxExe), p => p == logged.LogFile ? null : Unix(p), System32, out why);
        Assert.NotNull(linux);
        Assert.False(linux.IsNodeItself);
        Assert.DoesNotContain("--log-file", linux.Arguments);
        Assert.Contains(logged.LogFile, why);
    }

    [Fact]
    public void TheOptionsBecomeTheNodesCommandLine()
    {
        // The tests run on Linux too, where Path.Combine joins with '/', so the path is taken from the options.
        Assert.Equal(
            $"0 --port-file \"{Options.PortFile}\" --parent-token 3735928559 --parent-timeout 10 --server \"https://prod.openversus.org/\"",
            Options.Arguments(Options.PortFile));
        Assert.StartsWith("41234 --port-file \"/tmp/p.txt\" --parent-token 18446744073709551615 ", (Options with { Port = 41234, ParentToken = ulong.MaxValue }).Arguments("/tmp/p.txt"));
    }

    [Fact]
    public void OnWindowsTheWindowsNodeRunsFromItsFolderWithTheOptions()
    {
        var plan = NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options, Files(WindowsExe, LinuxExe), _ => throw new Xunit.Sdk.XunitException("no Wine, no path conversion"), System32, out string why);
        Assert.NotNull(plan);
        Assert.Equal("", why);
        Assert.Equal(WindowsExe, plan.Executable);
        Assert.Equal(Options.Arguments(Options.PortFile), plan.Arguments);
        Assert.Equal(Path.GetDirectoryName(WindowsExe), plan.WorkingDirectory);
        Assert.True(plan.IsNodeItself);
        Assert.Equal($"\"{WindowsExe}\" {plan.Arguments}", plan.CommandLine);
    }

    [Fact]
    public void UnderWineTheLinuxNodeIsPreferredAndStartedThroughStartExeWithLinuxPaths()
    {
        var plan = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options with { Port = 41234 }, Files(WindowsExe, LinuxExe), Unix, System32, out string why);
        Assert.NotNull(plan);
        Assert.Equal("", why);
        Assert.Equal(Path.Combine(System32, "start.exe"), plan.Executable);
        Assert.Equal("/unix \"/home/deck/game/plugins/OpenVersus/node/linux-x64/OVS.Rollback.Node\" 41234 --port-file \"/home/deck/game/plugins/OpenVersus/node/port-4242.txt\" --parent-token 3735928559 --parent-timeout 10 --server \"https://prod.openversus.org/\"", plan.Arguments);
        Assert.Equal(Path.GetDirectoryName(LinuxExe), plan.WorkingDirectory);
        Assert.False(plan.IsNodeItself);
    }

    [Fact]
    public void OnAMacTheLauncherIsStartedThroughStartExeFromTheNodeFolder()
    {
        string launcher = Path.Combine(Mod, "node", "OVS.Rollback.Node.sh");
        var plan = NodeLaunch.Plan(Mod, underWine: true, onMac: true, Options with { Port = 41234 }, Files(WindowsExe, LinuxExe, launcher), Unix, System32, out string why);
        Assert.NotNull(plan);
        Assert.Equal("", why);
        Assert.Equal(Path.Combine(System32, "start.exe"), plan.Executable);
        Assert.StartsWith("/unix \"/home/deck/game/plugins/OpenVersus/node/OVS.Rollback.Node.sh\" 41234 --port-file \"/home/deck/game/plugins/OpenVersus/node/port-4242.txt\" ", plan.Arguments);
        Assert.Equal(Path.Combine(Mod, "node"), plan.WorkingDirectory);
        Assert.False(plan.IsNodeItself);
        Assert.Contains("the node launcher", plan.Description);
    }

    [Fact]
    public void OnAMacWithoutTheLauncherTheLinuxNodeRunsAsBeforeAndOffAMacTheLauncherIsIgnored()
    {
        string launcher = Path.Combine(Mod, "node", "OVS.Rollback.Node.sh");
        var plan = NodeLaunch.Plan(Mod, underWine: true, onMac: true, Options, Files(WindowsExe, LinuxExe), Unix, System32, out _);
        Assert.NotNull(plan);
        Assert.Contains("the Linux node", plan.Description);
        plan = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(WindowsExe, LinuxExe, launcher), Unix, System32, out _);
        Assert.NotNull(plan);
        Assert.Contains("the Linux node", plan.Description);
        Assert.Equal(Path.GetDirectoryName(LinuxExe), plan.WorkingDirectory);
        // On a Mac with neither the launcher nor a Linux node, the Windows one under Wine, saying what is missing.
        plan = NodeLaunch.Plan(Mod, underWine: true, onMac: true, Options, Files(WindowsExe), _ => "/unused", System32, out _);
        Assert.NotNull(plan);
        Assert.Contains("no node launcher beside it", plan.Description);
    }

    [Fact]
    public void UnderWineWithoutALinuxNodeTheWindowsOneRuns()
    {
        var plan = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(WindowsExe), _ => "/unused", System32, out string why);
        Assert.NotNull(plan);
        Assert.Equal("", why);
        Assert.Equal(WindowsExe, plan.Executable);
        Assert.True(plan.IsNodeItself);
        Assert.Contains("under Wine", plan.Description);
    }

    [Fact]
    public void UnderWineAnUnconvertiblePathFallsBackToTheWindowsNodeAndSaysSo()
    {
        var plan = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(WindowsExe, LinuxExe), _ => null, System32, out string why);
        Assert.NotNull(plan);
        Assert.Equal(WindowsExe, plan.Executable);
        Assert.Contains("Linux path", why);
        Assert.Contains(LinuxExe, why);

        // The node converts but the port file does not: same fallback, naming the port file.
        plan = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(WindowsExe, LinuxExe), p => p == LinuxExe ? Unix(p) : null, System32, out why);
        Assert.NotNull(plan);
        Assert.Equal(WindowsExe, plan.Executable);
        Assert.Contains(Options.PortFile, why);

        var quoted = NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(WindowsExe, LinuxExe), _ => "/home/a\"b/node", System32, out why);
        Assert.NotNull(quoted);
        Assert.Equal(WindowsExe, quoted.Executable);
        Assert.Contains("quote", why);

        Assert.Null(NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(LinuxExe), _ => null, System32, out why));
    }

    [Fact]
    public void AQuoteInAnOptionRefusesToStartOnAnyPlatform()
    {
        Assert.Null(NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options with { PortFile = "C:\\odd\\\"\\port.txt" }, Files(WindowsExe), _ => null, System32, out string why));
        Assert.Contains("quote", why);
        Assert.Null(NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options with { ServerUrl = "http://x/\"" }, Files(WindowsExe), _ => null, System32, out why));
    }

    [Fact]
    public void WithNoNodeThereIsNoPlanAndTheReasonNamesBothPaths()
    {
        Assert.Null(NodeLaunch.Plan(Mod, underWine: true, onMac: false, Options, Files(), _ => null, System32, out string why));
        Assert.Contains(WindowsExe, why);
        Assert.Contains(LinuxExe, why);
        Assert.Null(NodeLaunch.Plan(Mod, underWine: false, onMac: false, Options, Files(LinuxExe), _ => null, System32, out why));
        Assert.DoesNotContain(LinuxExe, why);
    }

    [Theory]
    [InlineData("41234\n", 41234)]
    [InlineData("  65535 \r\n", 65535)]
    [InlineData("1", 1)]
    public void ThePortFileIsOneNumber(string text, int port) => Assert.Equal((ushort)port, PortFile.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-1")]
    [InlineData("+5")]
    [InlineData("4123x")]
    [InlineData("41234 41235")]
    public void AnythingElseInThePortFileIsNoPort(string? text) => Assert.Null(PortFile.Parse(text));

    [Fact]
    public void ThePortFileIsNamedForTheGameProcess()
    {
        Assert.Equal(Path.Combine(Mod, "node", "port-4242.txt"), PortFile.PathFor(Mod, 4242));
        Assert.NotEqual(PortFile.PathFor(Mod, 1), PortFile.PathFor(Mod, 2));
    }

    [Fact]
    public void SweepingRemovesOnlyOldPortFiles()
    {
        string mod = Path.Combine(Path.GetTempPath(), "ovs-node-sweep-" + Guid.NewGuid().ToString("N"));
        string node = Path.Combine(mod, "node");
        Directory.CreateDirectory(node);
        try
        {
            string old = Path.Combine(node, "port-1.txt");
            string fresh = Path.Combine(node, "port-2.txt");
            string other = Path.Combine(node, "node.appsettings.json");
            File.WriteAllText(old, "1\n");
            File.WriteAllText(fresh, "2\n");
            File.WriteAllText(other, "{}");
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(old, now - TimeSpan.FromHours(2));

            Assert.Equal(1, PortFile.Sweep(mod, now, TimeSpan.FromHours(1)));
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(other));
            Assert.Equal(0, PortFile.Sweep(Path.Combine(mod, "missing"), now, TimeSpan.FromHours(1)));
        }
        finally
        {
            Directory.Delete(mod, recursive: true);
        }
    }

    [Fact]
    public void TheKeepaliveIsTheNodesParentMessage()
    {
        // The node's P2P protocol: "OVSP2P", version 1, kind 6 (Parent), then the token little-endian.
        // Checked against the node on 2026-10-03: a node started with Node__ParentToken=42 stayed up on
        // these bytes and exited on the same bytes with token 43.
        byte[] bytes = ParentKeepAlive.Encode(0x0102030405060708);
        Assert.Equal(16, bytes.Length);
        Assert.Equal("OVSP2P"u8.ToArray(), bytes[..6]);
        Assert.Equal(1, bytes[6]);
        Assert.Equal(6, bytes[7]);
        Assert.Equal(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 }, bytes[8..]);
        Assert.Equal(ulong.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(ParentKeepAlive.Encode(ulong.MaxValue).AsSpan(8)));
    }

    // The keepalive loop, driven with a loopback socket standing in for the node and a short interval. The node itself is
    // never started: Port is set by hand, as the port file would.

    private static readonly TimeSpan ShortInterval = TimeSpan.FromMilliseconds(100);

    private static Socket StandIn(int port = 0)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
        return socket;
    }

    private static ushort PortOf(Socket socket) => (ushort)((IPEndPoint)socket.LocalEndPoint!).Port;

    /// <summary>The next keepalive at the stand-in, and where it came from; null when none comes within a second.</summary>
    private static IPEndPoint? NextKeepalive(Socket standIn, ulong token)
    {
        var buffer = new byte[2048];
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(1))
        {
            if (!standIn.Poll(100_000, SelectMode.SelectRead))
            {
                continue;
            }

            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length = standIn.ReceiveFrom(buffer, ref from);
            if (buffer.AsSpan(0, length).SequenceEqual(ParentKeepAlive.Encode(token)))
            {
                return (IPEndPoint)from;
            }
        }

        return null;
    }

    private static int CountKeepalives(Socket standIn, ulong token, TimeSpan during, Action? meanwhile = null)
    {
        var buffer = new byte[2048];
        var clock = Stopwatch.StartNew();
        int count = 0;
        while (clock.Elapsed < during)
        {
            meanwhile?.Invoke();
            if (!standIn.Poll(10_000, SelectMode.SelectRead))
            {
                continue;
            }

            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length = standIn.ReceiveFrom(buffer, ref from);
            if (buffer.AsSpan(0, length).SequenceEqual(ParentKeepAlive.Encode(token)))
            {
                count++;
            }
        }

        return count;
    }

    private static Thread RunKeepAlive(RollbackNode node, TimeSpan interval)
    {
        var thread = new Thread(() => node.RunKeepAlive(interval)) { IsBackground = true, Name = "test keepalive" };
        thread.Start();
        return thread;
    }

    private static void StopAndJoin(RollbackNode node, Thread thread)
    {
        node.Stop();
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)), "the keepalive loop ends after Stop");
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout)
            {
                return false;
            }

            Thread.Sleep(10);
        }

        return true;
    }

    private static int Count(List<NodeNotice> raised)
    {
        lock (raised)
        {
            return raised.Count;
        }
    }

    [Fact]
    public void ANoticeSentToTheKeepalivesSourceIsRaised_OneFromAnotherPortIsNot()
    {
        using var standIn = StandIn();
        using var stranger = StandIn();
        using var node = NodeNoticeTests.TestNode(out var raised);
        node.Port = PortOf(standIn);
        var thread = RunKeepAlive(node, ShortInterval);
        try
        {
            IPEndPoint? mod = NextKeepalive(standIn, node.Token);
            Assert.NotNull(mod);
            Assert.Equal(IPAddress.Loopback, mod.Address);

            // A valid notice for this launch, but from another port: nothing.
            stranger.SendTo(NodeNoticeTests.Notice(node.Token, 1, 8, "stranger", "x"), mod);
            Assert.False(WaitFor(() => Count(raised) > 0, TimeSpan.FromMilliseconds(400)));

            // The same id from the node's port: raised, once, even when sent twice.
            standIn.SendTo(NodeNoticeTests.Notice(node.Token, 1, 8, "Title", "Caption"), mod);
            standIn.SendTo(NodeNoticeTests.Notice(node.Token, 1, 8, "Title", "Caption"), mod);
            Assert.True(WaitFor(() => Count(raised) > 0, TimeSpan.FromSeconds(2)));
            Thread.Sleep(200);
            lock (raised)
            {
                Assert.Equal(new NodeNotice(1, 8, "Title", "Caption"), Assert.Single(raised));
            }
        }
        finally
        {
            StopAndJoin(node, thread);
        }
    }

    [Fact]
    public void KeepalivesKeepTheirCadenceWhileNoticesArriveAndAfterTheStandInCloses()
    {
        var standIn = StandIn();
        ushort port = PortOf(standIn);
        using var node = NodeNoticeTests.TestNode(out var raised);
        node.Port = port;
        var thread = RunKeepAlive(node, ShortInterval);
        try
        {
            IPEndPoint mod = NextKeepalive(standIn, node.Token)!;
            Assert.NotNull(mod);

            // A notice every few milliseconds for a second: the keepalives still come ten to the second.
            uint id = 0;
            var lastSent = Stopwatch.StartNew();
            int during = CountKeepalives(standIn, node.Token, TimeSpan.FromSeconds(1), () =>
            {
                if (lastSent.ElapsedMilliseconds >= 5)
                {
                    standIn.SendTo(NodeNoticeTests.Notice(node.Token, ++id, 8, "n", "c"), mod);
                    lastSent.Restart();
                }
            });
            Assert.InRange(during, 7, 13);
            Assert.True(WaitFor(() => Count(raised) == (int)id, TimeSpan.FromSeconds(2)), $"{Count(raised)} of {id} notices raised");

            // The stand-in goes away: a connected socket hears the closed port as an error, at the next receive on Windows
            // (a reset) and at the next send on Linux. Either way the loop neither spins nor ends.
            standIn.Dispose();
            int sentBefore = node.KeepalivesSent;
            Thread.Sleep(1000);
            int sentWhileClosed = node.KeepalivesSent - sentBefore;
            Assert.InRange(sentWhileClosed, 6, 13);
            Assert.True(node.ReceiveErrors + node.SendErrors > 0, "the closed port came back as an error");

            // A stand-in on the same port again: keepalives arrive at it.
            using var again = StandIn(port);
            int after = CountKeepalives(again, node.Token, TimeSpan.FromMilliseconds(600));
            Assert.InRange(after, 3, 8);
        }
        finally
        {
            standIn.Dispose();
            StopAndJoin(node, thread);
        }
    }

    [Fact]
    public void NotifyQuitIsTrueOnTheNodesAck()
    {
        using var standIn = StandIn();
        using var node = NodeNoticeTests.TestNode(out _);
        node.Port = PortOf(standIn);
        byte[]? quit = null;
        var answer = new Thread(() =>
        {
            var buffer = new byte[2048];
            if (!standIn.Poll(2_000_000, SelectMode.SelectRead))
            {
                return;
            }

            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length = standIn.ReceiveFrom(buffer, ref from);
            quit = buffer[..length];
            // Something that is not the ack first (the wrong token), then the ack.
            byte[] ack = [.. NodeMessages.EncodeQuit(node.Token)];
            ack[7] = NodeMessages.QuitAckKind;
            byte[] wrong = [.. ack];
            wrong[8] ^= 1;
            standIn.SendTo(wrong, from);
            standIn.SendTo(ack, from);
        });
        answer.Start();

        Assert.True(node.NotifyQuit(TimeSpan.FromSeconds(2)));
        Assert.True(answer.Join(TimeSpan.FromSeconds(3)));
        Assert.Equal(NodeMessages.EncodeQuit(node.Token), quit);
    }

    [Fact]
    public void NotifyQuitIsFalseOnSilenceWithinTheTimeout_AndWithoutAPort()
    {
        using var standIn = StandIn();
        using var node = NodeNoticeTests.TestNode(out _);
        Assert.False(node.NotifyQuit(TimeSpan.FromMilliseconds(200)));

        node.Port = PortOf(standIn);
        var clock = Stopwatch.StartNew();
        Assert.False(node.NotifyQuit(TimeSpan.FromMilliseconds(200)));
        Assert.InRange(clock.ElapsedMilliseconds, 150, 1000);
        Assert.True(standIn.Available > 0, "the quit reached the stand-in");
    }
}
