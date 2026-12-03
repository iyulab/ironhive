namespace IronHive.Providers.OpenAI.Compatible;

/// <summary>
/// The address and the key resolver of a config converted into one that holds a fixed address.
/// </summary>
internal static class AddressBoundKey
{
    /// <summary>
    /// Without an address resolver the key resolver goes along as it is. With one, the live key goes out only while the
    /// settings still answer the converted address; once they have moved on, the key read together with that address is sent
    /// instead - a key asked for then belongs to the server they moved to.
    /// </summary>
    public static (string Address, Func<string?>? KeyResolver) Bind(
        Func<string> resolveAddress, bool addressIsResolved, Func<string> resolveKey, Func<string?>? keyResolver)
    {
        var address = resolveAddress();
        if (keyResolver is null || !addressIsResolved)
            return (address, keyResolver);

        // A pair read while the settings were moving is read again, so the key kept for this address is its own.
        var key = resolveKey();
        for (var attempt = 0; attempt < 3 && resolveAddress() is var now && now != address; attempt++)
        {
            address = now;
            key = resolveKey();
        }

        var (boundAddress, boundKey) = (address, key);
        return (boundAddress, () =>
        {
            // The key first, then the address: a move in between is seen and its key is not used.
            var live = keyResolver();
            return resolveAddress() == boundAddress ? live : boundKey;
        });
    }
}
