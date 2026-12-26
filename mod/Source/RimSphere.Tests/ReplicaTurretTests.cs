using RimSphere.Protocol;
using Xunit;
using Flags = RimSphere.Protocol.ReplicaTurrets.Status;
using Row = RimSphere.Protocol.ReplicaTurrets.Row;

namespace RimSphere.Tests;

public sealed class ReplicaTurretTests
{
    private static readonly Row Basic = new(39, "Mortar", 3599, 0, 351, 0,
        new(31, 1), new(0, 1 + RemoteCommandPacket.PackCell(180, 59)), Flags.CanHold | Flags.CanForce,
        Magazine: 1, Loaded: "Shell_HE");
    private static readonly Row Ce = new(40, "HeavyTurret", 1800, 1755, 0, 45,
        new(52, 10), default, Flags.CombatExtended | Flags.CanReload | Flags.Manned | Flags.CanAimMode,
        4, 30, "Ammo_FMJ", "Ammo_AP", "BurstFire", "AimedShot", "torso", "Ammo_FMJ|Ammo_AP");

    private static ReplicaTurrets? Copy(ReplicaTurrets? value)
    {
        using var w = new BinaryPackWriter();
        ReplicaTurrets.Write(w, value);
        var r = new BinaryPackReader(w.WrittenSpan);
        var data = ReplicaTurrets.Read(ref r);
        Assert.Equal(0, r.Remaining);
        return data;
    }

    [Fact]
    public void SnapshotAndDeltaKeepCornerCellAndCeFields()
    {
        Assert.Null(Copy(null));
        var empty = Copy(new() { Full = true });
        Assert.True(empty!.Full);
        Assert.Empty(empty.Rows);
        var data = Copy(new() { Full = true, Rows = { Basic, Ce } });
        Assert.True(data!.Full);
        Assert.Equal(Basic, data.Rows[0]);
        Assert.Equal(Ce, data.Rows[1]);
        var delta = Copy(new() { Rows = { Ce } });
        Assert.False(delta!.Full);
        Assert.Equal(Ce, Assert.Single(delta.Rows));
    }

    [Fact]
    public void RejectsInvalidTargetsUnsafeCountsDuplicateIdsAndUnknownFlags()
    {
        Row[] invalid =
        [
            Basic with { Id = 0 }, Basic with { DefName = "" }, Basic with { Current = new(17, 0) },
            Basic with { Current = new(0, 1025) }, Basic with { Forced = new(0, 1 + (1024 << 16)) },
            Basic with { Angle = 3600 }, Basic with { Cooldown = -2 }, Basic with { Magazine = -1 },
            Basic with { Flags = (Flags)32768 }, Basic with { Selected = "invalid" },
            Ce with { AmmoChoices = new string('a', 4097) }, Ce with { Fire = new string('a', 65) }
        ];
        foreach (var row in invalid)
            Assert.Throws<InvalidDataException>(() => Copy(new() { Rows = { row } }));
        Assert.Throws<InvalidDataException>(() => Copy(new() { Rows = { Basic, Basic } }));
        var tooMany = new ReplicaTurrets();
        for (int i = 1; i <= ReplicaTurrets.MaxRows + 1; i++) tooMany.Rows.Add(Basic with { Id = i });
        Assert.Throws<InvalidDataException>(() => Copy(tooMany));
        var huge = new ReplicaTurrets();
        for (int i = 1; i <= 18; i++) huge.Rows.Add(Ce with { Id = i, AmmoChoices = new string('a', 4096) });
        Assert.Throws<InvalidDataException>(() => Copy(huge));
    }

    [Fact]
    public void CommandUsesOneTurretAndOneResolvedTarget()
    {
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTurret, Label = "target", DefName = "Mortar",
            ClickedThingIds = [39, 31], ClickX = 0.5f, ClickZ = 0.5f
        };
        using var w = new BinaryPackWriter();
        cmd.Write(w);
        var reader = new BinaryPackReader(w.WrittenSpan);
        var read = RemoteCommandPacket.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        Assert.Equal(cmd.ClickedThingIds, read.ClickedThingIds);
        Assert.Equal(cmd.DefName, read.DefName);
        Assert.Empty(read.PawnIds);
        Assert.Equal(RemoteCommandKind.EditTurret, read.Kind);
    }
}
