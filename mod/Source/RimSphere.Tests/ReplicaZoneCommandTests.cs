using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaZoneCommandTests
{
    private static ReplicaZoneEdit Copy(ReplicaZoneEdit edit)
    {
        using var w = new BinaryPackWriter();
        new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditZone, ZoneEdit = edit,
            PawnIds = edit.RequiresPawnControl ? [edit.PawnId] : []
        }.Write(w);
        var reader = new BinaryPackReader(w.WrittenSpan);
        var packet = RemoteCommandPacket.Read(ref reader);
        var read = packet.ZoneEdit;
        if (edit.RequiresPawnControl) Assert.Equal(edit.PawnId, Assert.Single(packet.PawnIds));
        Assert.Equal(0, reader.Remaining);
        return Assert.IsType<ReplicaZoneEdit>(read);
    }

    [Fact]
    public void PlanningAndShelfEditing_AreSeparateNamespacesAndPermissions()
    {
        foreach (var action in Enum.GetValues<ZoneAction>())
        {
            var edit = action switch
            {
                ZoneAction.Settings => new ReplicaZoneEdit { ZoneId = 7, AllowSow = true },
                ZoneAction.AssignPawn => new ReplicaZoneEdit { Action = action, ZoneId = 7, PawnId = 37 },
                ZoneAction.GroupSettings => new ReplicaZoneEdit { Action = action, ZoneId = 0, ExpectedMembers = [4, 3], Allow = ["Corn"], Priority = 5 },
                ZoneAction.ShelfLink => new ReplicaZoneEdit { Action = action, ZoneId = -1, ShelfIds = [4, 3] },
                ZoneAction.ShelfUnlink => new ReplicaZoneEdit { Action = action, ZoneId = 7, ExpectedMembers = [4, 3], ShelfIds = [3] },
                ZoneAction.GroupRename => new ReplicaZoneEdit { Action = action, ZoneId = 7, ExpectedMembers = [3], Name = "联组" },
                ZoneAction.ShelfSettings => new ReplicaZoneEdit
                {
                    Action = action, ZoneId = 7, Name = "Shelf", Allow = ["Steel"], Priority = 4
                },
                ZoneAction.Rename or ZoneAction.AreaRename => new ReplicaZoneEdit
                    { Action = action, ZoneId = 7, Name = "活动区 1" },
                ZoneAction.AreaColor => new ReplicaZoneEdit { Action = action, ZoneId = 7, Value = 0x554433ff },
                ZoneAction.CreateStockpile or ZoneAction.CreateGrowing or ZoneAction.HomeAdd or
                    ZoneAction.HomeRemove or ZoneAction.IgnoreRoof => new ReplicaZoneEdit
                    { Action = action, Value = action == ZoneAction.CreateStockpile ? 1 : 0, Cells = [0, 1, 7, 70000] },
                ZoneAction.Expand or ZoneAction.Shrink or ZoneAction.AreaAdd or ZoneAction.AreaRemove =>
                    new ReplicaZoneEdit { Action = action, ZoneId = 7, Cells = [1, 2, 3, 9] },
                ZoneAction.AreaCreate => new ReplicaZoneEdit { Action = action },
                _ => new ReplicaZoneEdit { Action = action, ZoneId = 7 }
            };
            var actual = Copy(edit);
            Assert.Equal(action, actual.Action);
            Assert.Equal(edit.ZoneId, actual.ZoneId);
            Assert.Equal(edit.Name, actual.Name);
            Assert.Equal(edit.Value, actual.Value);
            Assert.Equal(edit.Cells, actual.Cells);
            Assert.Equal(edit.Allow, actual.Allow);
            Assert.Equal(edit.Priority, actual.Priority);
            Assert.Equal(edit.PawnId, actual.PawnId);
            Assert.Equal(edit.ShelfIds, actual.ShelfIds);
            Assert.Equal(edit.ExpectedMembers, actual.ExpectedMembers);
            Assert.Equal(action == ZoneAction.AssignPawn, actual.RequiresPawnControl);
            Assert.Equal(action is not (ZoneAction.Settings or ZoneAction.ShelfSettings or ZoneAction.AssignPawn or ZoneAction.GroupSettings), actual.RequiresPlanning);
        }
    }

    [Fact]
    public void ShelfGroupOrderAndMembershipAreExplicit()
    {
        var existing = new ReplicaZoneEdit { Action = ZoneAction.ShelfLink, ZoneId = 0,
            ExpectedMembers = [25, 20], ShelfIds = [20, 33] };
        Assert.Equal(existing.ShelfIds, Copy(existing).ShelfIds);
        Assert.Equal("药品", Copy(new() { Action = ZoneAction.ShelfLink, ZoneId = -1, Name = "药品", ShelfIds = [2] }).Name);
        ReplicaZoneEdit[] invalid =
        [
            existing with { ShelfIds = [20, 25] }, existing with { ShelfIds = [5, 4] },
            existing with { ShelfIds = [20, 33, 33] }, existing with { ZoneId = -1 },
            existing with { ExpectedMembers = [20, 20] }, existing with { Priority = 3 },
            existing with { Action = ZoneAction.ShelfUnlink }, existing with { Action = ZoneAction.Delete },
            new() { Action = ZoneAction.GroupSettings, ZoneId = 1, Priority = 3 },
            new() { Action = ZoneAction.GroupSettings, ZoneId = 1, ExpectedMembers = [1], AllowSow = true },
            new() { Action = ZoneAction.ShelfLink, ZoneId = -1, ShelfIds = [1] },
            new() { Action = ZoneAction.ShelfLink, ZoneId = -1, ShelfIds = [1], Name = "<b>" }
        ];
        foreach (var edit in invalid) Assert.Throws<InvalidDataException>(() => Copy(edit));
    }

    [Fact]
    public void GroupSharesOneFilterAndCannotReuseAnyShelf()
    {
        var filter = new ReplicaStorageFilter(["Corn", "Steel"], ["Fresh"], new(0, 1), new(0, 6));
        var layer = new ReplicaZones.Layer(30, 30, [], [], [], [])
        {
            Shelves = [new(7, "Shelf", 3, filter)],
            Groups = [new(0, "食品", [new(18, "ShelfSmall"), new(4, "Shelf")], 4, filter),
                new(7, "材料", [new(16, "Shelf")], 2, filter)]
        };
        var groups = ReplicaZones.Pack(layer).Unpack().Groups;
        Assert.Equal(layer.Groups[0].Members, groups[0].Members);
        Assert.Equal(filter.Allowed, groups[0].Filter.Allowed);
        Assert.Equal(2, groups[1].Priority);
        Assert.Equal("材料", groups[1].Label);
        foreach (int id in new[] { 4, 7, 18, 0 })
            Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with
                { Groups = [layer.Groups[0], layer.Groups[1] with { Members = [new(id, "Shelf")] }] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Groups = [layer.Groups[1] with { Members = [] }] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with
            { Groups = [layer.Groups[0], layer.Groups[1] with { Id = 0 }] }));
    }

    [Fact]
    public void InvalidOrMixedZoneRequestsFailClosed()
    {
        ReplicaZoneEdit[] invalid =
        [
            new() { Action = ZoneAction.CreateStockpile, Value = 3, Cells = [1] },
            new() { Action = ZoneAction.CreateGrowing, ZoneId = 42, Cells = [1] },
            new() { Action = ZoneAction.Shrink, ZoneId = 4, Cells = [2, 2] },
            new() { Action = ZoneAction.Expand, ZoneId = 4, Cells = [1, 1048576] },
            new() { Action = ZoneAction.Delete, ZoneId = 4, Priority = 3 },
            new() { Action = ZoneAction.Rename, ZoneId = 4, Name = "<b>test</b>" },
            new() { Action = ZoneAction.AreaAdd, Cells = new int[ReplicaZoneEdit.MaxEditCells + 1] },
            new() { Action = ZoneAction.AreaRename, Name = " " },
            new() { Action = ZoneAction.AreaColor, Value = 0 },
            new() { Action = ZoneAction.ShelfSettings, ZoneId = 4, Name = "Shelf", Plant = "Plant_Rice" },
            new() { Action = ZoneAction.ShelfSettings, ZoneId = 4, Priority = 3 },
            new() { Action = ZoneAction.AssignPawn, ZoneId = -3, PawnId = 27 },
            new() { Action = ZoneAction.AssignPawn, ZoneId = 4 },
            new() { Action = ZoneAction.AssignPawn, ZoneId = 4, PawnId = 27, Priority = 2 },
            new() { Action = ZoneAction.AssignPawn, ZoneId = 4, PawnId = 27, Cells = [17] },
            new() { Action = ZoneAction.AreaDelete, ZoneId = 4, PawnId = 27 },
            new() { Action = (ZoneAction)255, ZoneId = 3 }
        ];
        foreach (var edit in invalid) Assert.Throws<InvalidDataException>(() => Copy(edit));
    }

    [Fact]
    public void Assignments_RoundTripUnrestrictedHomeAndNamedAreas_RejectMissingOrDuplicateTargets()
    {
        var layer = new ReplicaZones.Layer(50, 50, [], [], [], [])
        {
            Areas = [new(0, "牧场", 255, [50])],
            Assignments = [new(3, ReplicaZones.Unrestricted, false), new(7, ReplicaZones.HomeArea, true), new(9, 0, false)]
        };
        var packet = ReplicaZones.Pack(layer);
        Assert.Equal(layer.Assignments, packet.Unpack().Assignments);
        foreach (var row in layer.Assignments)
        {
            var actual = Copy(new() { Action = ZoneAction.AssignPawn, ZoneId = row.AreaId, PawnId = row.PawnId });
            Assert.Equal(row.AreaId, actual.ZoneId);
            Assert.True(actual.RequiresPawnControl);
            Assert.False(actual.RequiresPlanning);
        }
        Assert.False(packet.SameAs(ReplicaZones.Pack(layer with { Assignments = [new(3, 0, false)] })));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Areas = [] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Assignments = [new(0, 0, false)] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Assignments = [new(3, 0, true), new(3, -1, false)] }));
    }

    [Fact]
    public void AreaAndShelfSnapshots_AllowOverlappingIdsAndCellsAndShareDefinitions()
    {
        var filter = new ReplicaStorageFilter(["Steel", "WoodLog"], ["Fresh"], new(0, 1), new(0, 6));
        var layer = new ReplicaZones.Layer(250, 250, [0, 1], [], [],
            [new(9, "主仓", 0, false, false, "", false, false, 3, [0, 1], filter)])
        {
            Shelves = [new(9, "Shelf", 4, filter), new(12, "ShelfSmall", 2, filter)],
            Areas = [new(9, "活动区", 255, [0, 1]), new(12, "活动区 2", 255, [0, 2])]
        };
        var copy = ReplicaZones.Pack(layer).Unpack();
        Assert.Equal("活动区", copy.Areas[0].Label);
        Assert.Equal(layer.Areas[1].Cells, copy.Areas[1].Cells);
        Assert.Equal("ShelfSmall", copy.Shelves[1].DefName);
        Assert.Equal(4, copy.Shelves[0].Priority);
        Assert.Equal(filter.Allowed, copy.Shelves[0].Filter.Allowed);
        Assert.Equal(filter.BlockedSpecial, copy.Shelves[1].Filter.BlockedSpecial);
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Shelves = [layer.Shelves[0], layer.Shelves[0]] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(layer with { Areas = [layer.Areas[0], layer.Areas[0]] }));
    }
}
