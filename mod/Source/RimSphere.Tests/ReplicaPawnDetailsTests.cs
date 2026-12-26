using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaPawnDetailsTests
{
    [Theory]
    [InlineData(12, "Ammo_FMJ", "Ammo_AP", "BurstFire", "AimedShot", "torso")]
    [InlineData(0, "", "", "", "", "")]
    [InlineData(-1, "", "", "AutoFire", "SuppressFire", "automatic")]
    public void CombatExtended_JoinAndUpdateFollowSameWeapon(int rounds, string loaded, string selected,
        string fire, string aim, string target)
    {
        var row = new ReplicaPawnDetails
        {
            PawnId = 12, Held = { new(93, ReplicaHeldSlot.Equipment, "Rifle", "", 1, 95, 4, false) },
            CombatWeapon = new(93, "Rifle", rounds, loaded, selected, fire, aim, target)
        };
        var status = new ReplicaColonyStatus { Pawns = new() { Rows = { row, new() { PawnId = 13 } } } };
        var snapshot = MapSnapshotData.Decode(new MapSnapshotData { ColonyStatus = status }.Encode());
        Assert.Equal(row.CombatWeapon, snapshot.ColonyStatus!.Pawns!.Rows[0].CombatWeapon);
        Assert.Null(snapshot.ColonyStatus.Pawns.Rows[1].CombatWeapon);
        row.CombatWeapon = row.CombatWeapon with { Magazine = 3, LoadedAmmo = "Ammo_AP", SelectedAmmo = "Ammo_AP" };
        using var w = new BinaryPackWriter();
        new ReplicaDeltaBatchPacket { ColonyStatus = status }.Write(w);
        var r = new BinaryPackReader(w.WrittenSpan);
        Assert.Equal(row.CombatWeapon, ReplicaDeltaBatchPacket.Read(ref r).ColonyStatus!.Pawns!.Rows[0].CombatWeapon);
        Assert.Equal(0, r.Remaining);
    }

    [Theory]
    [InlineData(56, "OldWeapon", 5, ReplicaHeldSlot.Equipment)]
    [InlineData(57, "Rifle", 5, ReplicaHeldSlot.Equipment)]
    [InlineData(56, "Rifle", 5, ReplicaHeldSlot.Inventory)]
    [InlineData(56, "Rifle", -2, ReplicaHeldSlot.Equipment)]
    [InlineData(56, "Rifle", int.MaxValue, ReplicaHeldSlot.Equipment)]
    public void CombatExtended_UnmatchedExtensionCannotOverwriteBaseDetails(int id, string def, int magazine, ReplicaHeldSlot slot)
    {
        var row = new ReplicaPawnDetails
        {
            PawnId = 12, Held = { new(56, slot, "Rifle", "", 1, 95, 4, false) },
            CombatWeapon = new(id, def, magazine, "Ammo_FMJ", "Ammo_AP", "BurstFire", "AimedShot", "torso")
        };
        using var w = new BinaryPackWriter();
        ReplicaPawns.Write(w, new ReplicaPawns { Rows = { row } });
        var r = new BinaryPackReader(w.WrittenSpan);
        var result = Assert.Single(ReplicaPawns.Read(ref r)!.Rows);
        Assert.Null(result.CombatWeapon);
        Assert.Equal(row.Held, result.Held);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void CombatExtended_ReceiverSkipsStaleWeaponAndKeepsFollowingPawn()
    {
        var first = new ReplicaPawnDetails
        {
            PawnId = 12, Held = { new(56, ReplicaHeldSlot.Equipment, "Rifle", "", 1, 95, 4, false) },
            CombatWeapon = new(56, "Rifle", 12, "", "", "", "", "")
        };
        using var w = new BinaryPackWriter();
        ReplicaPawns.Write(w, new ReplicaPawns { Rows = { first, new() { PawnId = 13, SelfTend = true } } });
        var bytes = w.WrittenSpan.ToArray();
        int pos = bytes.AsSpan().LastIndexOf("Rifle"u8);
        Assert.True(pos > 0);
        bytes[pos] = (byte)'X'; // Only the extension now names another def.
        var r = new BinaryPackReader(bytes);
        var rows = ReplicaPawns.Read(ref r)!.Rows;
        Assert.Null(rows[0].CombatWeapon);
        Assert.Equal("Rifle", Assert.Single(rows[0].Held).DefName);
        Assert.Equal(13, rows[1].PawnId);
        Assert.True(rows[1].SelfTend);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void FullAndUpdatedDetails_KeepItemIdentityAndBodyPart()
    {
        var row = new ReplicaPawnDetails
        {
            PawnId = 11, Care = 3, Downed = true, SelfTend = true,
            Held =
            {
                new(42, ReplicaHeldSlot.Apparel, "Coat", "Cloth", 1, 32, 3, true),
                new(43, ReplicaHeldSlot.Equipment, "Rifle", "", 1, 91, 4, false),
                new(44, ReplicaHeldSlot.Inventory, "Medicine", "", 7, 20, 255, false)
            },
            Conditions =
            {
                new(90, "Cut", 3, 4.65f, 575, 120, 0.72f, false, true, "Knife"),
                new(91, "Cut", 4, 1f, 640, -1, 0f, true, true, "")
            },
            Operations = { new(5, "Surgery", 4, true) }
        };
        var status = new ReplicaColonyStatus { Pawns = new ReplicaPawns { Rows = { row } } };
        var snapshot = new MapSnapshotData { ColonyStatus = status };
        var restored = Assert.Single(MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!.Pawns!.Rows);
        Assert.Equal(row.Held, restored.Held);
        Assert.Equal(row.Conditions, restored.Conditions);
        Assert.Equal(row.Operations, restored.Operations);
        Assert.Equal(3, restored.Care);
        Assert.True(restored.SelfTend && restored.Downed);
        row.Held.RemoveAt(0);
        row.Conditions.RemoveAt(0);
        row.Operations.Clear();
        row.Downed = false;
        using var w = new BinaryPackWriter();
        new ReplicaDeltaBatchPacket { ColonyStatus = status }.Write(w);
        var r = new BinaryPackReader(w.WrittenSpan);
        var current = Assert.Single(ReplicaDeltaBatchPacket.Read(ref r).ColonyStatus!.Pawns!.Rows);
        Assert.Equal(43, current.Held[0].Id);
        Assert.Equal(91, Assert.Single(current.Conditions).Id);
        Assert.Empty(current.Operations);
        Assert.False(current.Downed);
        Assert.Equal(0, r.Remaining);
    }

    [Theory]
    [InlineData(ReplicaPawnAction.Drop)]
    [InlineData(ReplicaPawnAction.Consume)]
    [InlineData(ReplicaPawnAction.SetCare)]
    [InlineData(ReplicaPawnAction.SetSelfTend)]
    [InlineData(ReplicaPawnAction.AddOperation)]
    [InlineData(ReplicaPawnAction.CancelOperation)]
    [InlineData(ReplicaPawnAction.MoveOperation)]
    [InlineData(ReplicaPawnAction.SuspendOperation)]
    public void CommandPreservesPawnTargetAndPart(ReplicaPawnAction action)
    {
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditPawn, PawnIds = { 70 },
            PawnEdit = new() { Action = action, TargetId = 15, DefName = "Mod_Def", Value = -1, PartIndex = 17 }
        };
        using var w = new BinaryPackWriter();
        cmd.Write(w);
        var r = new BinaryPackReader(w.WrittenSpan);
        var edit = RemoteCommandPacket.Read(ref r);
        Assert.Equal(70, Assert.Single(edit.PawnIds));
        Assert.Equal(action, edit.PawnEdit!.Action);
        Assert.Equal(15, edit.PawnEdit.TargetId);
        Assert.Equal("Mod_Def", edit.PawnEdit.DefName);
        Assert.Equal(-1, edit.PawnEdit.Value);
        Assert.Equal(17, edit.PawnEdit.PartIndex);
        Assert.Equal(0, r.Remaining);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void InvalidInjuryIsRejected(float severity)
    {
        var row = new ReplicaPawnDetails { PawnId = 70, Conditions = { new(9, "Cut", 1, severity, 0, -1, 0, false, true, "") } };
        using var w = new BinaryPackWriter();
        ReplicaPawns.Write(w, new ReplicaPawns { Rows = { row } });
        Assert.Throws<InvalidDataException>(() =>
        {
            var r = new BinaryPackReader(w.WrittenSpan);
            ReplicaPawns.Read(ref r);
        });
    }
}
