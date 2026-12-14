using System.Buffers.Binary;
using System.Text;

namespace OpenVersus.P2P;

/// <summary>A notice from the mod's own rollback node: shown as it came, for <see cref="Seconds"/>.</summary>
/// <param name="Id">Counts up from 1 for the node's lifetime; an id is shown once.</param>
/// <param name="Seconds">How long the toast stays up.</param>
/// <param name="Title">The toast's first line, as the node wrote it.</param>
/// <param name="Caption">The toast's second line, as the node wrote it.</param>
public readonly record struct NodeNotice(uint Id, byte Seconds, string Title, string Caption);

/// <summary>
/// The datagrams the mod and its node exchange beside the parent keepalive (<see cref="ParentKeepAlive"/>). Each starts
/// with the same 8-byte header ("OVSP2P", version 1, kind) and the launch token (u64), all little-endian:
/// <list type="bullet">
/// <item>Notice (16), node to mod: then id u32, seconds u8, title and caption, each a u16 byte length and UTF-8.</item>
/// <item>ParentQuit (17), mod to node: the player is quitting. Nothing after the token.</item>
/// <item>ParentQuitAck (18), node to mod: the node has acted on the quit. Nothing after the token.</item>
/// </list>
/// The mod holds no wording: what a notice says is the node's.
/// </summary>
public static class NodeMessages
{
    /// <summary>A notice, node to mod.</summary>
    public const byte NoticeKind = 16;
    /// <summary>The player is quitting, mod to node.</summary>
    public const byte QuitKind = 17;
    /// <summary>The node's answer to a quit.</summary>
    public const byte QuitAckKind = 18;

    private const int TokenEnd = 16;
    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The notice in <paramref name="datagram"/>, when it is one for <paramref name="token"/> and decodes fully (no byte
    /// missing, none left over, valid UTF-8). False for anything else.
    /// </summary>
    public static bool TryDecodeNotice(ReadOnlySpan<byte> datagram, ulong token, out NodeNotice notice)
    {
        notice = default;
        if (!HasHeader(datagram, NoticeKind, token) || datagram.Length < TokenEnd + 5)
        {
            return false;
        }

        uint id = BinaryPrimitives.ReadUInt32LittleEndian(datagram[TokenEnd..]);
        byte seconds = datagram[TokenEnd + 4];
        int at = TokenEnd + 5;
        if (!TryReadText(datagram, ref at, out string title) || !TryReadText(datagram, ref at, out string caption) || at != datagram.Length)
        {
            return false;
        }

        notice = new NodeNotice(id, seconds, title, caption);
        return true;
    }

    /// <summary>The quit datagram for <paramref name="token"/>: 16 bytes.</summary>
    public static byte[] EncodeQuit(ulong token) => Encode(QuitKind, token);

    /// <summary>Whether <paramref name="datagram"/> is the node's answer to a quit for <paramref name="token"/>.</summary>
    public static bool IsQuitAck(ReadOnlySpan<byte> datagram, ulong token) => datagram.Length == TokenEnd && HasHeader(datagram, QuitAckKind, token);

    private static byte[] Encode(byte kind, ulong token)
    {
        var bytes = new byte[TokenEnd];
        "OVSP2P"u8.CopyTo(bytes);
        bytes[6] = 1;
        bytes[7] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), token);
        return bytes;
    }

    private static bool HasHeader(ReadOnlySpan<byte> datagram, byte kind, ulong token) =>
        datagram.Length >= TokenEnd
        && datagram[..6].SequenceEqual("OVSP2P"u8)
        && datagram[6] == 1
        && datagram[7] == kind
        && BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..]) == token;

    private static bool TryReadText(ReadOnlySpan<byte> datagram, ref int at, out string text)
    {
        text = "";
        if (datagram.Length - at < 2)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16LittleEndian(datagram[at..]);
        at += 2;
        if (datagram.Length - at < length)
        {
            return false;
        }

        try
        {
            text = s_strictUtf8.GetString(datagram.Slice(at, length));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        at += length;
        return true;
    }
}

/// <summary>
/// Which notice ids have been raised for one node launch: ids count up from 1, so an id at or below the last one raised
/// is a repeat. A new node (a new <see cref="RollbackNode"/>) starts a new one.
/// </summary>
internal sealed class NoticeIds
{
    private uint _last;

    /// <summary>True, and remembered, when <paramref name="id"/> is above every id raised before.</summary>
    public bool IsNew(uint id)
    {
        if (id <= _last)
        {
            return false;
        }

        _last = id;
        return true;
    }
}
