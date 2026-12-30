using Verse;

namespace RimSphere.Client;

// Read the selected game language on demand, including after returning to the menu.
internal static partial class RimText
{
    internal static bool Chinese => UsesChinese(LanguageDatabase.activeLanguage?.folderName);
}
