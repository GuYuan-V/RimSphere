"""Only an explicit successful deity check can close a prior deity fault."""
from pathlib import Path
import tempfile
import unittest

from content_evidence import Content, HEADER
from report import COLUMNS, records


class DeityReviewTests(unittest.TestCase):
    def observe(self, rid, result, note, check="ideology.deity", name="OAGene_TerritorialHegemony",
                dtype="MemeDef", engine_log=True):
        run = self.root / rid
        owner = run / "Owner"
        owner.mkdir(parents=True)
        profile = run / "workshop.txt"
        profile.write_text("demo", encoding="utf8")
        (owner / "workshop.tsv").write_text(
            "\t".join(COLUMNS) + "\ndemo\t101\t1\t0\t" + "a" * 64, encoding="utf8")
        if engine_log:
            (owner / "output.log").write_text("RimWorld 1.7", encoding="utf8")
        errors = int(result == "ERROR")
        status = "REVIEW" if errors else "NO_ROUNDTRIP"
        rows = [HEADER, ["demo", "101", "", "", "package", "LOADED", "assemblies=0"],
                ["demo", "101", dtype, name, check, result, note],
                ["demo", "101", "", "", "package.summary", status,
                 f"resolved=1 roundtrips=0 skipped=0 errors={errors}"]]
        (owner / "workshop-content.tsv").write_text(
            "\n".join("\t".join(r) for r in rows), encoding="utf8")
        (owner / "localprobe.log").write_text(
            f"WORKSHOP_CONTENT packs=1 exercised=0 roundtrips=0 errors={errors} ms=1", encoding="utf8")
        self.content.analyze(run, profile, rid, "fixture")

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.content = Content({"101": {"workshopId": "101", "package": "demo"}}, str)
        self.observe("01", "ERROR", "NullReferenceException")

    def test_only_asserted_rules_clear_the_same_definition_without_inflating_counts(self):
        note = "memeConcept available in both rule sets"
        self.observe("02", "RESOLVED", note, check="def.lookup")
        self.observe("03", "RESOLVED", note, name="Rabbitish_Ideolaw")
        self.observe("04", "RESOLVED", note, dtype="GoodwillSituationDef")
        self.observe("05", "RESOLVED", "no entity or gameplay test")
        self.observe("06", "RESOLVED", note, engine_log=False)
        self.assertEqual(self.content.export(self.root)["pendingReviewPackages"], 1)
        self.observe("07", "RESOLVED", note)
        summary = self.content.export(self.root)
        self.assertEqual(summary["pendingReviewPackages"], 0)
        self.assertEqual(summary["complete"]["ERROR"], 1)
        self.assertEqual(summary["complete"]["RESOLVED"], 6)
        self.assertEqual((summary["uniqueRoundtrips"], summary["uniqueCreated"]), (0, 0))
        rows = list(records(self.root / "content-reviews.csv"))
        self.assertEqual([(r["最近异常运行"], r["后续同项运行"]) for r in rows], [("01", "07")])
        self.observe("08", "ERROR", "Deity concept missing")
        self.assertEqual(self.content.export(self.root)["pendingReviewPackages"], 1)


if __name__ == "__main__":
    unittest.main()
