using System.Buffers.Binary;
using System.Net;
using System.Text;
using OpenVersus.P2P;

namespace OpenVersus.Tests;

/// <summary>
/// The datagrams between the mod and its rollback node. The three vectors are the plan's wire contract, which the node's
/// repository tests against too: they are written out here byte by byte, not built with the code under test.
/// </summary>
public class NodeNoticeTests
{
    private const ulong Token = 0x0102030405060708;

    // Notice (16): token, id 7, seconds 8, title "A", caption "bc".
    private static readonly byte[] NoticeVector =
        [0x4F, 0x56, 0x53, 0x50, 0x32, 0x50, 0x01, 0x10, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, 0x07, 0x00, 0x00, 0x00, 0x08, 0x01, 0x00, 0x41, 0x02, 0x00, 0x62, 0x63];

    // ParentQuit (17), mod to node.
    private static readonly byte[] QuitVector = [0x4F, 0x56, 0x53, 0x50, 0x32, 0x50, 0x01, 0x11, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01];

    // ParentQuitAck (18), node to mod.
    private static readonly byte[] QuitAckVector = [0x4F, 0x56, 0x53, 0x50, 0x32, 0x50, 0x01, 0x12, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01];

    [Fact]
    public void TheNoticeVectorDecodes()
    {
        Assert.True(NodeMessages.TryDecodeNotice(NoticeVector, Token, out NodeNotice notice));
        Assert.Equal(new NodeNotice(7, 8, "A", "bc"), notice);
    }

    [Fact]
    public void TheQuitIsTheVector() => Assert.Equal(QuitVector, NodeMessages.EncodeQuit(Token));

    [Fact]
    public void TheQuitAckVectorIsAnAck()
    {
        Assert.True(NodeMessages.IsQuitAck(QuitAckVector, Token));
        Assert.False(NodeMessages.IsQuitAck(QuitAckVector, Token + 1));
        Assert.False(NodeMessages.IsQuitAck(QuitVector, Token));
        Assert.False(NodeMessages.IsQuitAck(NoticeVector, Token));
    }

    [Fact]
    public void ANoticeForAnotherTokenIsNoNotice()
    {
        // The vector itself, decoded for a token one higher: only the token differs.
        Assert.False(NodeMessages.TryDecodeNotice(NoticeVector, 0x0102030405060709, out _));
    }

    [Fact]
    public void TheParentKeepaliveKindIsNoNotice()
    {
        byte[] kind6 = [.. NoticeVector];
        kind6[7] = 6;
        Assert.False(NodeMessages.TryDecodeNotice(kind6, Token, out _));
        Assert.False(NodeMessages.TryDecodeNotice(ParentKeepAlive.Encode(Token), Token, out _));
    }

    [Fact]
    public void ATruncatedNoticeIsNoNotice()
    {
        for (int length = 0; length < NoticeVector.Length; length++)
        {
            Assert.False(NodeMessages.TryDecodeNotice(NoticeVector.AsSpan(0, length), Token, out _), $"length {length}");
        }
    }

    [Fact]
    public void ALengthPrefixPastTheEndIsNoNotice()
    {
        byte[] title = [.. NoticeVector];
        title[21] = 0xFF; // title length 255 in a 28-byte datagram
        Assert.False(NodeMessages.TryDecodeNotice(title, Token, out _));

        byte[] caption = [.. NoticeVector];
        caption[24] = 3; // caption "bc" claims three bytes
        Assert.False(NodeMessages.TryDecodeNotice(caption, Token, out _));
    }

    [Fact]
    public void ABadHeaderOrBytesLeftOverAreNoNotice()
    {
        byte[] magic = [.. NoticeVector];
        magic[0] = (byte)'X';
        Assert.False(NodeMessages.TryDecodeNotice(magic, Token, out _));

        byte[] version = [.. NoticeVector];
        version[6] = 2;
        Assert.False(NodeMessages.TryDecodeNotice(version, Token, out _));

        Assert.False(NodeMessages.TryDecodeNotice([.. NoticeVector, 0], Token, out _));
    }

    [Fact]
    public void AMultiByteNoticeDecodes()
    {
        byte[] datagram = Notice(Token, 3, 8, "Spieler üß left", "— caption");
        Assert.True(NodeMessages.TryDecodeNotice(datagram, Token, out NodeNotice notice));
        Assert.Equal(new NodeNotice(3, 8, "Spieler üß left", "— caption"), notice);
    }

    [Fact]
    public void AnIdIsRaisedOnce()
    {
        var ids = new NoticeIds();
        Assert.True(ids.IsNew(1));
        Assert.False(ids.IsNew(1));
        Assert.True(ids.IsNew(3));
        Assert.False(ids.IsNew(2));
        Assert.False(ids.IsNew(0));
        Assert.True(ids.IsNew(4));
    }

    [Fact]
    public void TheNodeRaisesANoticeOncePerIdAndOnlyFromItsOwnAddress()
    {
        using var node = TestNode(out var raised);
        node.Port = 45000;
        var fromNode = new IPEndPoint(IPAddress.Loopback, 45000);

        node.OnDatagram(Notice(node.Token, 1, 8, "A", "b"), fromNode);
        node.OnDatagram(Notice(node.Token, 1, 8, "A again", "b"), fromNode);
        node.OnDatagram(Notice(node.Token, 2, 8, "C", "d"), new IPEndPoint(IPAddress.Loopback, 45001));
        node.OnDatagram(Notice(node.Token, 2, 8, "C", "d"), new IPEndPoint(IPAddress.Parse("127.0.0.2"), 45000));
        node.OnDatagram(Notice(node.Token, 2, 8, "C", "d"), null);
        node.OnDatagram(Notice(node.Token + 1, 2, 8, "C", "d"), fromNode);
        node.OnDatagram(Notice(node.Token, 2, 8, "E", "f"), fromNode);

        Assert.Equal(["A", "E"], raised.Select(n => n.Title));
    }

    [Fact]
    public void AHandlerThatThrowsIsLoggedAndTheNextNoticeStillArrives()
    {
        var log = new ListLogger();
        using var node = new RollbackNode(Path.Combine(Path.GetTempPath(), "ovs-no-such-mod"), "http://ovs.test", "", underWine: false, log);
        node.Port = 45000;
        var seen = new List<uint>();
        node.NoticeReceived = n =>
        {
            seen.Add(n.Id);
            throw new InvalidOperationException("boom");
        };

        node.OnDatagram(Notice(node.Token, 1, 8, "A", "b"), new IPEndPoint(IPAddress.Loopback, 45000));
        node.OnDatagram(Notice(node.Token, 2, 8, "C", "d"), new IPEndPoint(IPAddress.Loopback, 45000));

        Assert.Equal([1u, 2u], seen);
        Assert.Contains(log.Lines, l => l.Contains("boom"));
    }

    /// <summary>A node that is never started (no process), with its notices collected.</summary>
    internal static RollbackNode TestNode(out List<NodeNotice> raised, ListLogger? log = null)
    {
        var node = new RollbackNode(Path.Combine(Path.GetTempPath(), "ovs-no-such-mod"), "http://ovs.test", "", underWine: false, log ?? new ListLogger());
        var list = new List<NodeNotice>();
        node.NoticeReceived = n =>
        {
            lock (list)
            {
                list.Add(n);
            }
        };
        raised = list;
        return node;
    }

    /// <summary>A notice as the node writes it, per the wire section of the plan.</summary>
    internal static byte[] Notice(ulong token, uint id, byte seconds, string title, string caption)
    {
        byte[] t = Encoding.UTF8.GetBytes(title);
        byte[] c = Encoding.UTF8.GetBytes(caption);
        var bytes = new byte[16 + 4 + 1 + 2 + t.Length + 2 + c.Length];
        "OVSP2P"u8.CopyTo(bytes);
        bytes[6] = 1;
        bytes[7] = 16;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), token);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), id);
        bytes[20] = seconds;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(21), (ushort)t.Length);
        t.CopyTo(bytes, 23);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(23 + t.Length), (ushort)c.Length);
        c.CopyTo(bytes, 25 + t.Length);
        return bytes;
    }
}
