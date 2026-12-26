using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

public static partial class RemoteControlHost
{
    // The native equipment and melee gizmos inspect Find.Selector, including
    // for single-pawn queries. Swap the list reference only during synchronous
    // main-thread calls. Never invoke Select/Deselect or modify the user's list.
    // Callers must first resolve the permitted pawns for this command.
    internal static IDisposable SelectForRemote(IEnumerable<Pawn> pawns) => new RemoteSelection(pawns);

    private sealed class RemoteSelection : IDisposable
    {
        private static readonly AccessTools.FieldRef<Selector, List<object>> Selected =
            AccessTools.FieldRefAccess<Selector, List<object>>("selected");
        private readonly Selector _selector;
        private readonly List<object> _previous;

        internal RemoteSelection(IEnumerable<Pawn> pawns)
        {
            _selector = Find.Selector;
            _previous = Selected(_selector);
            Selected(_selector) = pawns.Cast<object>().ToList();
        }

        public void Dispose() => Selected(_selector) = _previous;
    }
}
