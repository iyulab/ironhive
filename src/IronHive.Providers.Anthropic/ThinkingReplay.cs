using System.Security.Cryptography;
using System.Text;
using IronHive.Abstractions.Messages.Content;

namespace IronHive.Providers.Anthropic;

/// <summary>How much of a conversation's earlier thinking goes back to the API.</summary>
internal enum ThinkingReplayMode
{
    /// <summary>Every signed block, where it was.</summary>
    Whole,

    /// <summary>Every signed block, and the API drops those whose earlier content changed.</summary>
    DropMismatched,

    /// <summary>None: the endpoint refused a block and does not take the setting above.</summary>
    None,
}

/// <summary>One translation's thinking: what may be sent, and what was.</summary>
internal sealed class ThinkingReplay
{
    public ThinkingReplayMode Mode { get; init; } = ThinkingReplayMode.Whole;

    /// <summary>Whether a block (by <see cref="IdOf"/>) is known not to be Anthropic's.</summary>
    public Func<string, bool> LeftOut { get; init; } = static _ => false;

    /// <summary>The blocks the translation put in the request, in order, with their place on the wire.</summary>
    public List<SentThinking> Sent { get; } = [];

    /// <summary>What the API verifies a block by: the signature, or the data of a redacted one. Null when it has none.</summary>
    public static string? IdOf(ThinkingMessageContent thinking)
    {
        var id = thinking.Format == ThinkingFormat.Secure ? thinking.Value : thinking.Signature;
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    /// The blocks to leave out after the API refused the one at <paramref name="place"/> as not its own. It checks them in
    /// order, so those before it are good. A conversation changes provider between turns, so the rest of the earlier turns goes
    /// with it while the open turn's own thinking stays - unless that is where the refused block is.
    /// </summary>
    public IEnumerable<string> RefusedAt((int Message, int Block)? place)
    {
        var first = place is var (message, block) ? Sent.FindIndex(s => s.Message == message && s.Block == block) : -1;
        if (first < 0)
            return Sent.Select(s => s.Id);

        var inOpenTurn = Sent[first].InOpenTurn;
        return Sent.Skip(first).Where(s => s.InOpenTurn == inOpenTurn).Select(s => s.Id);
    }
}

/// <summary>A thinking block in a request: its message and block index on the wire, and what it is recognised by.</summary>
internal readonly record struct SentThinking(int Message, int Block, string Id, bool InOpenTurn);

/// <summary>What the API has refused, so that the next request does not ask again; the oldest entries are forgotten.</summary>
internal sealed class RefusedThinking
{
    private const int Capacity = 1024;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ThinkingReplayMode> _known = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public ThinkingReplayMode ModeOf(string conversation)
    {
        lock (_lock)
            return _known.GetValueOrDefault(Key("c", conversation));
    }

    public void SetMode(string conversation, ThinkingReplayMode mode) => Set(Key("c", conversation), mode);

    public bool IsForeign(string id)
    {
        lock (_lock)
            return _known.ContainsKey(Key("b", id));
    }

    public void AddForeign(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            Set(Key("b", id), ThinkingReplayMode.None);
    }

    private void Set(string key, ThinkingReplayMode mode)
    {
        lock (_lock)
        {
            if (!_known.ContainsKey(key))
            {
                _order.Enqueue(key);
                if (_order.Count > Capacity)
                    _known.Remove(_order.Dequeue());
            }
            _known[key] = mode;
        }
    }

    // A signature can be several kilobytes long; its hash is enough to recognise it.
    private static string Key(string kind, string value)
        => kind + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
