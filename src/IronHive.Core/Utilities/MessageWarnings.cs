using IronHive.Abstractions.Messages;

namespace IronHive.Core.Utilities;

/// <summary>Collects the warnings of several generation calls into the one response that answers for all of them.</summary>
internal static class MessageWarnings
{
    /// <summary>Every distinct warning of both lists, in order of arrival; null when there is none.</summary>
    public static IReadOnlyList<MessageWarning>? Union(
        IReadOnlyList<MessageWarning>? earlier, IReadOnlyList<MessageWarning>? later)
    {
        if (later is not { Count: > 0 })
            return earlier;

        return earlier is not { Count: > 0 } ? later : [.. earlier.Union(later)];
    }
}
