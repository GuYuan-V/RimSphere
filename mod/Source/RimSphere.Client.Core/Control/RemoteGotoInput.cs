namespace RimSphere.Client.Control;

internal static class RemoteGotoInput
{
    // Existing FloatMenuQuery fields: IntValue distinguishes an actual click
    // from a menu preview, BoolFlag carries the player's queue-order binding.
    internal const int RightClick = 1;

    internal static bool ShouldMove(int input, int selected, bool anyDrafted,
        IEnumerable<(bool Disabled, bool Goto, bool Automatic)> options, bool openGround = true)
    {
        if (input != RightClick || !anyDrafted || !openGround) return false;
        bool anyOption = false, canMove = false;
        foreach (var option in options)
        {
            anyOption = true;
            if (option.Disabled) continue;
            // Let the player choose when the target also offers an interaction.
            if (!option.Goto || !option.Automatic) return false;
            canMove = true;
        }
        // Vanilla Selector also tries a group move for an empty multiselect
        // menu. The host still checks reachability for each drafted pawn.
        return canMove || (!anyOption && selected > 1);
    }
}
