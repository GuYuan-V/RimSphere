using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Letter? localOnly, hostFirst, guestFirst;

    // Run only in the disposable -CheckLetters pair. Files synchronize actions,
    // while all evidence of delivery comes from the two actual letter stacks.
    private static void CheckLetters(Map map, long elapsed)
    {
        if (elapsed > (owner ? 120000 : 55000)) { Finish("letter timeout stage=" + stage); return; }
        if (map != Find.CurrentMap || elapsed < 1500) return;
        const string local = "RSL-Local", first = "RSL-HostFirst", repeated = "RSL-SameLabel";
        const string instant = "RSL-Immediate", refresh = "RSL-Refresh", final = "RSL-Final";
        const string direct = "RSL-DirectInsert";
        var stack = Find.LetterStack;
        var letters = stack.LettersListForReading;
        int Count(string label) => letters.Count(l => l.Label.Resolve() == label);
        Letter Deliver(string label)
        {
            var letter = LetterMaker.MakeLetter(label, label, LetterDefOf.NeutralEvent);
            stack.ReceiveLetter(letter, playSound: false);
            if (!letters.Contains(letter)) throw new InvalidOperationException("letter fixture suppressed " + label);
            return letter;
        }

        if (owner)
        {
            if (Count(local) != 0) { Finish("guest local letter leaked"); return; }
            if (guestFirst != null && !letters.Contains(guestFirst))
            { Finish("guest removed host letter"); return; }
            switch (stage)
            {
                case 0 when Seen("letters-ready"):
                    hostFirst = Deliver(first);
                    Advance("letters-first");
                    break;
                case 1 when Seen("letters-observed"):
                    stack.RemoveLetter(hostFirst!);
                    if (Count(first) != 0) { Finish("host close failed"); return; }
                    guestFirst = Deliver(repeated);
                    Advance("letters-second");
                    break;
                case 2 when Seen("letters-guest-closed"):
                    var temporary = Deliver(instant);
                    stack.RemoveLetter(temporary);
                    if (Count(instant) != 0) { Finish("same-frame close failed"); return; }
                    // A different letter forces an actual panel refresh on the guest.
                    Deliver(refresh);
                    Advance("letters-refresh");
                    break;
                case 3 when Seen("letters-refreshed"):
                    var duplicate = Deliver(repeated);
                    if (duplicate.ID == guestFirst!.ID || Count(repeated) != 2)
                    { Finish("distinct ID fixture failed"); return; }
                    Log("LETTERS_HOST_RETAINED");
                    // Simulate a mod bypassing ReceiveLetter and a third player's
                    // snapshot before the next poll. The actual guest must still
                    // receive this letter even if the host closes it immediately.
                    var inserted = LetterMaker.MakeLetter(direct, direct, LetterDefOf.NeutralEvent);
                    letters.Add(inserted);
                    var sessions = (System.Collections.IDictionary)AccessTools.Field(typeof(ReplicaHostSampler), "SessionsByMap").GetValue(null)!;
                    var session = sessions[map]!;
                    var box = AccessTools.Field(session.GetType(), "Letters").GetValue(session)!;
                    var snapshot = (List<RemoteLetterDto>)AccessTools.Method(box.GetType(), "Snapshot").Invoke(box, [true])!;
                    if (snapshot.Count(l => l.Label == direct) != 1) { Finish("snapshot lost direct insert"); return; }
                    stack.RemoveLetter(inserted);
                    Deliver(final);
                    Advance("letters-final");
                    break;
            }
            return;
        }

        if (localOnly != null && !letters.Contains(localOnly))
        { Finish("unrelated guest letter removed"); return; }
        switch (stage)
        {
            case 0:
                localOnly = Deliver(local);
                Advance("letters-ready");
                break;
            case 1 when Count(first) == 1:
                Advance("letters-observed");
                break;
            case 2 when Count(repeated) == 1:
                if (Count(first) != 1) { Finish("host removed guest letter"); return; }
                Log("LETTERS_HOST_CLOSED_FIRST");
                guestFirst = letters.Single(l => l.Label.Resolve() == repeated);
                stack.RemoveLetter(guestFirst);
                if (Count(repeated) != 0) { Finish("guest close failed"); return; }
                Advance("letters-guest-closed");
                break;
            case 3 when Count(refresh) == 1:
                if (Count(first) != 1 || Count(repeated) != 0 || Count(instant) != 1)
                { Finish("lost, resurrected or dropped same-frame letter"); return; }
                Log("LETTERS_GUEST_CLOSED_FIRST SAME_FRAME_DELIVERED");
                Advance("letters-refreshed");
                break;
            case 4 when Count(final) == 1:
                if (Count(local) != 1 || Count(first) != 1 || Count(instant) != 1 || Count(direct) != 1 ||
                    Count(repeated) != 1 || letters.Contains(guestFirst!))
                { Finish("same-label or local letter mismatch"); return; }
                Log("LETTERS_SAME_LABEL_NEW_ID LOCAL_PRESERVED DIRECT_INSERT_DELIVERED");
                Finish("completed");
                break;
        }
    }
}
