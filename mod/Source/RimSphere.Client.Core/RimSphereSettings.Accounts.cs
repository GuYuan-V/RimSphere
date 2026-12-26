using RimSphere.Transport;
using Verse;

namespace RimSphere.Client;

public sealed partial class RimSphereSettings
{
    private readonly ServerAccounts _accounts = new();

    internal void ExposeAccounts()
    {
        string? saved = Scribe.mode == LoadSaveMode.Saving ? _accounts.Save() : null;
        Scribe_Values.Look(ref saved, "serverAccounts");
        if (Scribe.mode != LoadSaveMode.LoadingVars) return;

        // Import the old pair while its original address is still available,
        // before the settings window or a failed connection can change it.
        _accounts.Load(saved, LastServerAddress, PlayerId, AuthToken);
        PlayerId = AuthToken = "";
    }

    internal (string PlayerId, string AuthToken) AccountFor(string address) => _accounts.AccountFor(address);

    internal void RememberAccount(string address, string playerId, string authToken) =>
        _accounts.RememberAccount(address, playerId, authToken);
}
