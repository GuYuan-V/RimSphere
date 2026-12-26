using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// Main thread only. Waylith skips Update entirely on focus loss when this
// runtime flag is off, so enable it before the guest switches windows.
internal static class ReplicaBackground
{
    private static bool _attached, _originalRuntime, _originalPreference, _userChanged;

    internal static void Update(bool active)
    {
        if (!_attached)
        {
            if (!active) return;
            _originalRuntime = Application.runInBackground;
            _originalPreference = Prefs.RunInBackground;
            _userChanged = false;
            _attached = true;
        }

        // Changing any unrelated option can also call PrefsData.Apply and
        // reset the engine flag. An actual preference change takes precedence
        // for the rest of this session, including a later switch back to off.
        if (Prefs.RunInBackground != _originalPreference) _userChanged = true;
        if (!active)
        {
            _attached = false;
            if (!_userChanged && !_originalRuntime && Application.runInBackground)
                Application.runInBackground = false;
        }
        else if (!_userChanged && !Application.runInBackground)
            Application.runInBackground = true;
    }
}
