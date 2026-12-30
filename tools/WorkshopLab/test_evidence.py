"""Synthetic fixtures only. Never read Workshop files or launch game processes."""
import json
import tempfile
import unittest
from pathlib import Path

import evidence
import report
from content_evidence import DIAGNOSTICS, HEADER
from live_samples import GROUND, PUPA
from runtime_evidence import fingerprint, module_status


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        parent = report.BASE/"plan/synthetic-only"
        parent.mkdir(parents=True, exist_ok=True)
        self.root = Path(tempfile.mkdtemp(dir=parent))
        self.plan = self.root/"plan"
        self.plan.mkdir()
        self.out = self.root/"evidence"
        self.mods = {
            k: dict(workshopId=k, package=p, name=p, missing=[], versions=["1.7"], duplicates=[], deps=[])
            for k, p in [("100", "brrainz.harmony"), ("101", "demo"), ("102", "fixture2")]
        }
        self.packages = ["brrainz.harmony", "ludeon.rimworld", "demo"]
        self.profile = self.plan/"A.txt"
        self.profile.write_text("\n".join(self.packages), encoding="utf8")
        self.folders = ["100", "Core", "101", "RimSphere", "RimSphereLocalProbe"]

    def register(self, index, number, status="PASS", error="", control=False):
        run = self.root/index/("Probe-20261201-0010%02d-000" % number)
        run.mkdir(parents=True)
        (run/"workshop.txt").write_bytes(self.profile.read_bytes())
        packages = self.packages if control else self.packages + list(evidence.LAB)
        for side in (["Owner"] if control else evidence.SIDES):
            folder = run/side
            (folder/"Config").mkdir(parents=True)
            xml = "<root><activeMods>"+"".join(f"<li>{p}</li>" for p in packages)+"</activeMods></root>"
            (folder/"Config/ModsConfig.xml").write_text(xml, encoding="utf8")
            (folder/"output.log").write_text("RimWorld 1.7.0001\nSave data folder overridden to LOCAL\n"
                "Command line arguments: -QuitAfterBoot\n"+error, encoding="utf8")
            if not control:
                table = [report.COLUMNS] + [[p, f, "1", "0", "a"*64] for p, f in zip(packages, self.folders)]
                (folder/"workshop.tsv").write_text("\n".join("\t".join(row) for row in table), encoding="utf8")
                marks = ["WORKSHOP_MANIFEST packs=5", *evidence.ORDERS[side],
                         "GROUND_ITEMS count=45 missing=0 mismatches=0", "LAB_PASS"]
                (folder/"localprobe.log").write_text("\n".join(marks), encoding="utf8")
        if control:
            report.save(run.parent/"controls.csv", "Run List ExitCode Verification", [[run,self.profile,0,0]])
        else:
            report.save(run.parent/"results.csv", "Run List Scenario Status Reason",
                        [[run,self.profile,"Orders",status,"token=unsafe-value"]])
        return run

    def analyze(self):
        (self.plan/"manifest.json").write_text(json.dumps(self.mods), encoding="utf8")
        return evidence.generate(self.root, self.plan, self.out)

    def manifests(self, run, value):
        packages = self.packages + list(evidence.LAB)
        table = [report.COLUMNS] + [[p, f, "1", "0", fingerprint([value])] for p, f in zip(packages, self.folders)]
        for side in evidence.SIDES:
            (run/side/"workshop.tsv").write_text("\n".join("\t".join(row) for row in table), encoding="utf8")
            (run/side/"workshop-defs.tsv").write_text("\n".join(p+"\t"+value for p in packages), encoding="utf8")

    def steam_replay(self):
        # Two actual Workshop directories declare the same ID. The replay
        # only carries the in-game Steam selector, not a directory sidecar.
        self.mods["102"]["package"] = "demo"
        self.profile = self.plan/"recover/G11-steam.txt"
        self.profile.parent.mkdir()
        original = self.plan/"groups/G11.txt"
        original.parent.mkdir()
        original.write_text("\n".join(self.packages), encoding="utf8")
        original.with_suffix(".json").write_text('{"workshop":{"demo":"101"}}', encoding="utf8")
        self.packages[2] = "demo_steam"
        self.profile.write_text("\n".join(self.packages), encoding="utf8")
        run = self.register("orders", 1)
        (run/"check-orders.flag").touch()
        self.manifests(run, "Verse.ThingDef/Tool")
        self.content(run)
        self.with_ground(run)
        for path in [run/"Owner/workshop-content.tsv", *(run/s/"workshop-ground.tsv" for s in evidence.SIDES)]:
            path.write_bytes(path.read_bytes().replace(b"demo\t", b"demo_steam\t"))
        return run, original

    def test_steam_replay_retains_raw_package_in_every_table(self):
        run, _ = self.steam_replay()
        result = self.analyze()
        self.assertEqual((result["paired"], result["completed"]), (2, 2))
        self.assertEqual(result["content"]["completeRuns"], 1)
        self.assertEqual(result["live"]["passedSamples"], 1)
        self.assertEqual(result["runtime"]["definitionsAndScene"], 2)
        detail = list(report.records(self.out/"observations.csv"))
        self.assertEqual([x["工坊ID"] for x in detail], ["100", "101"])
        self.assertEqual(detail[1]["房主目录"], "101")
        self.assertEqual(detail[1]["客机目录"], "101")
        self.assertEqual(report.expected(self.profile, run, self.mods)[1]["demo_steam"], "101")

    def test_steam_replay_requires_unambiguous_original_and_order(self):
        run, original = self.steam_replay()
        original.write_text("ludeon.rimworld\nbrrainz.harmony\ndemo", encoding="utf8")
        self.assertEqual(self.analyze()["completed"], 0)
        original.write_text("brrainz.harmony\nludeon.rimworld\ndemo", encoding="utf8")
        other = self.plan/"fresh/groups/G11.txt"
        other.parent.mkdir(parents=True)
        other.write_bytes(original.read_bytes())
        other.with_suffix(".ids").write_text("100\n102", encoding="utf8")
        self.assertIn("原清单目录映射冲突 demo", report.expected(self.profile, run, self.mods)[2])
        self.assertEqual(self.analyze()["completed"], 0)

    def test_steam_replay_requires_agreeing_directory_sidecars(self):
        run, original = self.steam_replay()
        original.with_suffix(".ids").write_text("102", encoding="utf8")
        self.assertIn("工坊映射和目录表不一致", report.expected(self.profile, run, self.mods)[2])
        self.assertEqual(self.analyze()["completed"], 0)

    def test_steam_replay_does_not_trust_the_observed_directory(self):
        run, _ = self.steam_replay()
        for side in evidence.SIDES:
            path = run/side/"workshop.tsv"
            path.write_bytes(path.read_bytes().replace(b"demo_steam\t101\t", b"demo_steam\t102\t"))
            self.assertEqual(self.analyze()["completed"], 0)
            detail = {x["工坊ID"]:x for x in report.records(self.out/"observations.csv")}
            self.assertEqual(detail["102"]["请求"], "0")
            self.assertEqual(detail["101"]["指纹一致"], "0")
            self.assertEqual(detail["101"]["房主"], "0")

    def test_steam_explicit_map_does_not_relax_the_actual_selector(self):
        run, _ = self.steam_replay()
        mapping = self.profile.with_suffix(".json")
        mapping.write_text('{"workshop":{"demo_steam":"101"}}', encoding="utf8")
        self.assertEqual(self.analyze()["completed"], 2)
        mapping.write_text('{"workshop":{"demo_steam":"100"}}', encoding="utf8")
        self.assertEqual(self.analyze()["completed"], 0)
        mapping.write_text('{"workshop":{"demo":"101"}}', encoding="utf8")
        for side in evidence.SIDES:
            path = run/side/"workshop.tsv"
            path.write_bytes(path.read_bytes().replace(b"demo_steam\t", b"demo\t"))
        self.assertEqual(self.analyze()["completed"], 0)

    def test_steam_unique_literal_and_missing_source(self):
        self.packages[2] = "demo_steam"
        self.profile.write_text("\n".join(self.packages), encoding="utf8")
        run = self.register("orders", 1)
        self.assertEqual(self.analyze()["completed"], 2)
        self.mods["102"]["package"] = "demo_steam"
        self.assertEqual(report.expected(self.profile, run, self.mods)[1]["demo_steam"], "102")
        self.assertEqual(self.analyze()["completed"], 0)
        self.mods["102"]["package"] = "demo"
        self.assertIn("同名包未指定目录 demo_steam", report.expected(self.profile, run, self.mods)[2])
        self.assertEqual(self.analyze()["completed"], 0)

    def test_identical_summary_cannot_hide_corrupt_definitions(self):
        run = self.register("groups", 1)
        self.manifests(run, "Verse.ThingDef/Tool")
        result = self.analyze()
        self.assertEqual(result["runtime"]["nonemptyDefinitions"], 2)
        self.assertEqual(result["runtime"]["targeted"], 0)
        friend = run/"Friend/workshop-defs.tsv"
        friend.write_text(friend.read_text().replace("Tool", "Different"), encoding="utf8")
        self.assertEqual(self.analyze()["runStates"], {"运行未过或缺证": 1})
        # Even if the two index files agree, a mismatched Def-only digest fails.
        (run/"Owner/workshop-defs.tsv").write_bytes(friend.read_bytes())
        self.assertEqual(self.analyze()["completed"], 0)

    def test_unnamed_def_is_reported_without_inventing_a_desync(self):
        run = self.register("groups", 1)
        self.manifests(run, "Verse.SoundDef/")
        result = self.analyze()
        self.assertEqual(result["runtime"]["blankDefNames"], 5)
        self.assertEqual(result["runtime"]["definitionsAndScene"], 2)

    def test_later_runtime_evidence_can_fail_passing_startup(self):
        run = self.register("groups", 1)
        for side in evidence.SIDES:
            with (run/side/"localprobe.log").open("a", encoding="utf8") as log:
                log.write("\nLIVE_MODS totalWithProbe=5 ammo=True containers=False smartCombat=False\n")
                log.write("HOST_GRASS id=1 expected=True yield=Hay" if side=="Owner" else
                          "GUEST_GRASS id=1 expected=True present=False")
        self.assertEqual(self.analyze()["completed"], 0)
        errors = next(report.records(self.out/"runs.csv"))["失败或缺证"]
        self.assertIn("启用标记不符", errors)
        self.assertIn("草地投射", errors)

    def test_optional_modules_and_reused_dependency(self):
        options = [(1, "a.dll", "0"*32, {}), (2, "a.dll", "1"*32, {}),
                   (3, "b.dll", "2"*32, {"IfModActive": "demo"})]
        row = ("101", "0", "1", fingerprint([], ["1"*32]))
        providers = {}
        self.assertEqual(module_status(row, [], options, set(), providers)[1], "a.dll")
        self.assertEqual(module_status(row, [], options, {"demo"}, providers)[1], "")
        self.assertEqual(module_status(row, [], options[:1], set(), providers)[1], "a.dll")

    def test_map_requires_observed_ticks_and_separates_manual_stop(self):
        for n, ticks, code in [(1, 120, "0"), (2, 119, "0"), (3, 120, "-1")]:
            run = self.root/("maps"+str(n))/("Probe-20261201-00300%d-000" % n)
            folder = run/"Owner"
            (folder/"Config").mkdir(parents=True)
            (run/"workshop.txt").write_bytes(self.profile.read_bytes())
            packages = self.packages + [evidence.OBSERVER]
            xml = "<root><activeMods>"+"".join(f"<li>{p}</li>" for p in packages)+"</activeMods></root>"
            (folder/"Config/ModsConfig.xml").write_text(xml, encoding="utf8")
            (folder/"output.log").write_text("RimWorld 1.7.0001\nSave data folder overridden to LOCAL\n"
                "Command line arguments: -quicktest\nInitializing new game with mods:\n" +
                "\n".join(" - "+p for p in packages) + "\n[MapCheck] home=1 colonists=3 tick=0\n" +
                f"[MapCheck] advanced home=1 colonists=3 tick={ticks}\n", encoding="utf8")
            report.save(run.parent/"play-controls.csv", "Run List Stop ExitCode Observer Status Verification",
                        [[run, self.profile, "process-exit", code, "True", "PASS" if n != 3 else "CRASH", "0"]])
        stats = self.analyze()
        self.assertEqual(stats["mapTrials"], {"建图推进通过":1, "仅初始化或未推进":1, "非零退出，原因未证":1})
        self.assertEqual(stats["completed"], 0)
        (self.out/"manual-stops.txt").write_text("Probe-20261201-003003-000\n", encoding="utf8")
        self.assertEqual(self.analyze()["mapTrials"]["人工结束"], 1)

    def content(self, run, failed=False):
        folder = run/"Owner"
        (run/"request-content.flag").write_text("1", encoding="utf8")
        rows = [HEADER,
                ["brrainz.harmony", "100", "", "", "package", "LOADED", "assemblies=0"],
                ["brrainz.harmony", "100", "", "", "package.summary", "NO_ROUNDTRIP",
                 "resolved=0 roundtrips=0 skipped=0 errors=0"],
                ["demo", "101", "", "", "package", "LOADED", "assemblies=0"]]
        if failed:
            rows.append(["demo", "101", "ThingDef", "Tool", "gift.batch.2", "ERROR", "IOException token=unsafe-value"])
        rows.extend([
            ["demo", "101", "ThingDef", "Tool", "item.make", "CREATED", "Thing"],
            ["demo", "101", "ThingDef", "Tool", "item.ground", "ROUNDTRIP", "count=1"],
            ["demo", "101", "ThingDef", "Tool", "item.gift", "ROUNDTRIP", "batch=1"],
            ["demo", "101", "ThingDef", "Door", "build.location", "REJECTED", "x=1 z=1"],
            ["demo", "101", "RecipeDef", "Operation", "recipe", "SKIP", "surgery requires a patient"],
            ["demo", "101", "JobDef", "Job", "def.lookup", "RESOLVED", "no entity or gameplay test"],
            ["demo", "101", "SoundDef", "S", "def.lookup", "UNRESOLVED", ""],
            ["demo", "101", "ThingDef", "T", "def.lookup", "SHADOWED", "other"],
            ["demo", "101", "", "", "package.summary", "REVIEW" if failed else "EXERCISED",
             f"resolved=4 roundtrips=2 skipped=1 errors={int(failed)}"]])
        (folder/"workshop-content.tsv").write_text("\n".join("\t".join(r) for r in rows), encoding="utf8")
        with (folder/"localprobe.log").open("a", encoding="utf8") as f:
            f.write(f"\nWORKSHOP_CONTENT packs=2 exercised=1 roundtrips=2 errors={int(failed)} ms=18\n")

    def test_host_evidence_keeps_batch_errors_and_deduplicates(self):
        self.content(self.register("groups8", 1), failed=True)
        self.content(self.register("groups9", 2))
        result = self.analyze()
        self.assertEqual(result["runtime"]["targeted"], 0)
        self.assertEqual(result["runStates"]["完成，房主检查待查"], 1)
        host = result["content"]
        self.assertEqual(host["completeRuns"], 2)
        self.assertEqual(host["roundtripPackages"], 1)
        self.assertEqual(host["uniqueRoundtrips"], 2)
        self.assertEqual(host["uniqueCreated"], 1)
        self.assertEqual(host["complete"]["ROUNDTRIP"], 4)
        self.assertEqual(host["complete"]["ERROR"], 1)
        self.assertEqual(host["lastErrorPackages"], 0)
        for k in ["REJECTED", "SKIP", "RESOLVED", "SHADOWED", "UNRESOLVED"]:
            self.assertEqual(host["complete"][k], 2)
        self.assertNotIn("unsafe-value", (self.out/"content-errors.csv").read_text(encoding="utf-8-sig"))

    def diagnostic(self, run, *rows):
        path = run/"Owner/workshop-content-diagnostics.tsv"
        path.write_text("\n".join("\t".join(row) for row in [DIAGNOSTICS, *rows]), encoding="utf8")

    def test_roundtrip_cannot_mask_game_error_or_late_verify_frame(self):
        run = self.register("groups8", 1, "FAIL")
        self.content(run)
        (run/"Owner/output.log").write_text(
            "ERROR Unrelated startup error\nINFO Playing\n"
            "ERROR Duplicate load ID Verb_CompVerbOwner_Tool24563_0: token=unsafe-value\n" +
            "   at Verse.Log.Error(...)\n"*16 +
            "   at RimSphere.Client.Transfer.ScribeTransferPacker.UnpackItems(...)\n"
            "   at RimSphereLab.Trial.VerifyWorkshopContent(Map map)\n"
            "WARN Replaced verb Verse.Verb/CompEquippable_Tool24563_0; saved data changed\n"
            "   at RimSphereLab.Trial.<VerifyWorkshopContent>g__Transfer|1\n"
            "INFO done\n", encoding="utf8")
        host = self.analyze()["content"]
        self.assertEqual(host["sources"]["双端登记-FAIL"]["completeRuns"], 1)
        self.assertEqual(host["engineErrors"], 2)
        self.assertEqual(host["probeEngineErrors"], 1)
        self.assertEqual(host["probeEngineWarnings"], 1)
        self.assertEqual(host["pendingReviewPackages"], 1)
        self.assertEqual(host["observed"]["ERROR"], 0)
        links = list(report.records(self.out/"content-engine-links.csv"))
        self.assertEqual([(r["定义名"], r["检查项"], r["复核"]) for r in links], [("Tool","item.gift","REVIEW")]*2)
        mods = list(report.records(self.out/"content-mods.csv"))
        self.assertEqual(mods[1]["最近结果"], "REVIEW")
        self.assertEqual(mods[0]["最近结果"], "无实体回环")
        self.assertEqual(next(report.records(self.out/"content-runs.csv"))["复核"], "REVIEW")
        for path in self.out.glob("content-*.csv"):
            self.assertNotIn("unsafe-value", path.read_text(encoding="utf-8-sig"))
        # A later failed or unrelated run must not erase the failure, nor replace the last complete record.
        second = self.register("groups9", 2, "FAIL")
        (second/"request-content.flag").touch()
        self.assertEqual(self.analyze()["content"]["pendingReviewPackages"], 1)
        self.assertEqual(list(report.records(self.out/"content-mods.csv"))[1]["最近完整运行"], run.name)
        self.content(self.register("groups10", 3))
        self.assertEqual(self.analyze()["content"]["pendingReviewPackages"], 0)
        self.assertEqual(next(report.records(self.out/"content-reviews.csv"))["复核"], "后续同项未再报错")

    def test_unattributed_check_error_is_not_assigned_to_entire_group(self):
        run = self.register("groups8", 1)
        self.content(run)
        (run/"Owner/output.log").write_text(
            "ERROR Cannot draw radius ring of radius 200\n   at RimWorld.GenConstruct.CanPlaceBlueprintAt(...)\n"
            "   at RimSphereLab.Trial.VerifyWorkshopContent(...)\n", encoding="utf8")
        host = self.analyze()["content"]
        self.assertEqual(host["unlocatedErrors"], 1)
        self.assertEqual(host["everReviewPackages"], 0)
        link = next(report.records(self.out/"content-engine-links.csv"))
        self.assertEqual((link["复核"], link["检查项"]), ("REVIEW-未定位", "build.location"))
        self.diagnostic(run, ["Demo","101","Door","build.validate","Cannot draw radius ring of radius 200"])
        host = self.analyze()["content"]
        self.assertEqual(host["unlocatedErrors"], 0)
        self.assertEqual(host["probeEngineErrors"], 1)
        self.assertEqual(host["matchedDiagnostics"], 1)
        link = next(report.records(self.out/"content-engine-links.csv"))
        self.assertEqual([link[c] for c in ["房主引擎行","诊断表行","定义名","检查项"]], ["1","2","Door","build.location"])

    def test_multiline_diagnostics_and_suppressed_events_preserve_occurrences(self):
        run = self.register("groups8", 1)
        self.content(run)
        (run/"Owner/output.log").write_text("ERROR same issue\n  detailed stack\nERROR same issue\n", encoding="utf8")
        self.diagnostic(run, ["demo","101","Tool","gift","same issue detailed stack"],
                        ["demo","101","Door","build.validate","same issue"],
                        ["demo","101","Tool","gift","hidden token=unsafe-value"])
        host = self.analyze()["content"]
        self.assertEqual(host["probeEngineErrors"], 3)
        self.assertEqual(host["matchedDiagnostics"], 2)
        self.assertEqual(host["standaloneDiagnostics"], 1)
        links = list(report.records(self.out/"content-engine-links.csv"))
        self.assertEqual([(r["房主引擎行"],r["定义名"]) for r in links], [("1","Tool"), ("3","Door"), ("","Tool")])
        self.assertNotIn("unsafe-value", (self.out/"content-engine-links.csv").read_text(encoding="utf-8-sig"))

    def test_error_match_prefers_live_check_over_same_startup_message(self):
        run = self.register("groups8", 1)
        self.content(run)
        self.diagnostic(run, ["demo", "101", "Tool", "gift", "Repeated"])
        (run/"Owner/output.log").write_text(
            "ERROR Repeated\nINFO End of startup\nERROR Repeated\n"
            "   at RimSphereLab.Trial.VerifyWorkshopContent(Map map)\n", encoding="utf8")
        host = self.analyze()["content"]
        self.assertEqual(host["engineErrors"], 2)
        self.assertEqual(host["probeEngineErrors"], 1)
        self.assertEqual(next(report.records(self.out/"content-engine-links.csv"))["房主引擎行"], "3")

    def test_transfer_lot_preserves_candidates_and_only_names_exact_match(self):
        run = self.register("groups8", 1)
        self.content(run)
        table = run/"Owner/workshop-content.tsv"
        table.write_text(table.read_text(encoding="utf8")
            .replace("Door\tbuild.location\tREJECTED","Tool2\titem.gift\tROUNDTRIP")
            .replace("roundtrips=2","roundtrips=3"), encoding="utf8")
        probe = run/"Owner/localprobe.log"
        probe.write_text(probe.read_text(encoding="utf8").replace("roundtrips=2","roundtrips=3"), encoding="utf8")
        self.diagnostic(run, ["demo","101","Tool,Tool2","gift","generic error"],
                        ["demo","101","Tool,Tool2","gift","duplicate parent=Tool1234"],
                        ["demo","101","Tool,Tool2","gift","ambiguous parent=Tool21234"])
        host = self.analyze()["content"]
        self.assertEqual(host["pendingReviewPackages"], 1)
        self.assertEqual(host["unlocatedErrors"], 2)
        links = list(report.records(self.out/"content-engine-links.csv"))
        self.assertEqual([r["定义名"] for r in links], ["", "Tool", ""])
        self.assertEqual(links[0]["复核"], "REVIEW-仅批次")
        self.assertEqual(links[0]["诊断候选定义"], "Tool,Tool2")

    def test_diagnostic_package_and_def_are_validated_before_linking(self):
        run = self.register("groups8", 1)
        self.content(run)
        for variant in [["demo","102","Tool","gift","Wrong directory"], ["demo","101","Bad","gift","Wrong definition"],
                        ["demo","101","Tool","gift"]]:
            self.diagnostic(run, variant)
            host = self.analyze()["content"]
            self.assertEqual(host["completeRuns"], 0)
            self.assertEqual(host["everReviewPackages"], 0)

    def test_host_rejects_missing_footer_or_unexpected_directory(self):
        run = self.register("groups8", 1)
        self.content(run)
        src = run/"Owner/workshop-content.tsv"
        whole = src.read_text(encoding="utf8")
        for variant in [whole.rsplit("\n", 1)[0], whole.replace("demo\t101", "demo\t102"),
                        whole.replace("roundtrips=2", "roundtrips=1"), whole.replace("resolved=4", "resolved=6"),
                        whole+"\npartial"]:
            src.write_text(variant, encoding="utf8")
            summary = self.analyze()["content"]
            self.assertEqual(summary["completeRuns"], 0)
            self.assertEqual(summary["observed"]["ROUNDTRIP"], 2)
            self.assertEqual(summary["uniqueRoundtrips"], 0)

    def test_independent_owner_does_not_count_as_pair(self):
        self.analyze()
        run = self.root/"merged"/"Probe-20261201-001001-000"
        folder = run/"Owner"
        folder.mkdir(parents=True)
        (run/"workshop.txt").write_bytes(self.profile.read_bytes())
        (folder/"workshop.tsv").write_text("\t".join(report.COLUMNS) + "\n" + "\n".join(
            f"{p}\t{k}\t0\t0\t{fingerprint([])}" for p, k in zip(self.packages, self.folders)), encoding="utf8")
        sources = [(run, self.profile), (folder, self.profile)]
        result = evidence.generate(self.root, self.plan, self.out, extras=sources)
        self.assertEqual(result["content"]["runs"], 1)
        self.assertEqual(result["content"]["completeRuns"], 0)
        self.content(run)
        host = evidence.generate(self.root, self.plan, self.out, extras=sources, content_only=True)
        self.assertEqual(host["roundtripPackages"], 1)
        self.assertEqual(result["paired"], 0)
        self.assertEqual(result["completed"], 0)

    def test_latest_failure_retains_earlier_success(self):
        self.register("z-first", 1)
        self.register("a-second", 2, "FAIL")
        for _ in range(2):
            result = self.analyze()
            self.assertEqual(result["runs"], 2)
            self.assertEqual(result["individual"], 1)
            self.assertEqual(result["latestStates"], {"运行未过或缺证": 2, "仅静态": 1})
            demo = list(report.records(self.out/"mods.csv"))[1]
            self.assertEqual(demo["完成结果"], "场景通过")
            self.assertEqual(demo["单项结果"], "运行未过或缺证")

    def fixture(self, index, number, status="PASS", age=False):
        package = PUPA if age else "demo"
        self.mods["101"]["package"] = self.packages[2] = package
        self.profile.write_text("\n".join(self.packages), encoding="utf8")
        run = self.register(index, number, status)
        self.manifests(run, "Verse.PawnKindDef/zhuer" if age else "Verse.ThingDef/Tool")
        self.content(run)
        table = run/"Owner/workshop-content.tsv"
        if age:
            table.write_text(table.read_text(encoding="utf8").replace("demo", PUPA),encoding="utf8")
        (run/"check-orders.flag").touch()
        return run

    def with_ground(self, run, skip=False):
        (run/"orders-workshop-ground").write_text("0" if skip else "1", encoding="utf8")
        for side in ("Owner","Friend"):
            owner = side == "Owner"
            table = [GROUND, ["brrainz.harmony","100"] + [""]*10 + ["SKIP","no item definitions in package"],
                     ["demo","101"] + [""]*10 + ["SKIP","nonstandard class Book=2"]]
            if not skip:
                table.append(["demo","101","Tool","19089","14","13","1","Steel","Good","99","True",
                              "Verse.ThingWithComps", "SPAWNED" if owner else "MATCH", "weapon"])
            (run/side/"workshop-ground.tsv").write_text("\n".join("\t".join(r) for r in table),encoding="utf8")
            with (run/side/"localprobe.log").open("a",encoding="utf8") as f:
                n = int(not skip)
                f.write(f"\nWORKSHOP_GROUND_HOST sampledPacks={n} samples={n} skips=2 errors=0\n" if owner else
                        f"\nWORKSHOP_GROUND_GUEST expected={n} matched={n} errors=0\n")

    def test_separate_ground_samples_by_batch_and_actual_runner_result(self):
        for i,status in enumerate(("PASS","PASS","REVIEW","FAIL"),1):
            self.with_ground(self.fixture("batch"+str(i),i,status))
        live = self.analyze()["live"]
        self.assertEqual(live["groundRuns"], {"PASS":2, "REVIEW":1, "FAIL":1})
        self.assertEqual((live["observedMatches"],live["passedSamples"],live["uniquePassedDefinitions"]),(4,2,1))
        self.assertEqual((live["passedPackages"],live["onlySkippedPackages"]), (1,1))
        self.assertEqual(live["passedKinds"], {"weapon":2})
        demo = list(report.records(self.out/"live-ground-mods.csv"))[1]
        self.assertEqual(demo["最近实物结果"], "FAIL")
        self.assertEqual(demo["最近通过"],"Probe-20261201-001002-000")
        self.assertEqual(demo["跳过行"],"4")

    def test_ground_skip_zero_is_not_a_pass_or_missing_batch(self):
        self.with_ground(self.fixture("groups8", 1), True)
        self.fixture("older", 2)
        live = self.analyze()["live"]
        self.assertEqual(live["passedPackages"],0)
        self.assertEqual(live["groundRuns"],{"全跳过":1,"无实物记录":1})
        self.assertEqual([r["目录实物结果"] for r in report.records(self.out/"live-ground-packs.csv")],
                         ["无物品定义","已跳过","未命中","未命中"])

    def test_ground_rejects_false_matches_missing_guest_or_changing_directory(self):
        run = self.fixture("groups8", 1)
        self.with_ground(run)
        witness = run/"Friend/workshop-ground.tsv"
        original = witness.read_text(encoding="utf8")
        for bad in ["", original.rsplit("\n",1)[0], original.replace("101","102"), original.replace("Good","Awful"),
                    original.replace("19089","19090"), original.replace("MATCH","ERROR"),
                    original.replace("Steel","Wood"),original.replace("True","False"),original.replace("Tool","Bad")]:
            witness.write_text(bad,encoding="utf8")
            summary = self.analyze()
            self.assertEqual(summary["live"]["passedSamples"],0)
            self.assertEqual(summary["completed"],0)
        witness.write_text(original,encoding="utf8")
        owner = run/"Owner/workshop-ground.tsv"
        owner.write_text(owner.read_text(encoding="utf8").replace("demo\t101","demo\t102"),encoding="utf8")
        witness.write_text(original.replace("demo\t101","demo\t102"),encoding="utf8")
        self.assertEqual(self.analyze()["live"]["passedSamples"],0)

    def test_ground_uses_unique_ids_and_checks_summary_and_initial_definition(self):
        run = self.fixture("groups8", 1)
        self.with_ground(run)
        (run/"orders-workshop-ground").write_text("0",encoding="utf8")
        self.assertEqual(self.analyze()["live"]["passedSamples"],0)
        self.with_ground(run)
        self.manifests(run, "Verse.ThingDef/NotTool")
        self.assertEqual(self.analyze()["live"]["passedSamples"],0)
        self.manifests(run, "Verse.ThingDef/Tool")
        for side in ("Owner","Friend"):
            extra = (run/side/"workshop-ground.tsv").read_text(encoding="utf8").splitlines()[-1]
            with (run/side/"workshop-ground.tsv").open("a",encoding="utf8") as f:
                f.write("\n"+extra)
            log = run/side/"localprobe.log"
            log.write_text(log.read_text(encoding="utf8").replace("samples=1","samples=2").replace(
                "expected=1 matched=1", "expected=2 matched=2"),encoding="utf8")
        (run/"orders-workshop-ground").write_text("2",encoding="utf8")
        self.assertEqual(self.analyze()["live"]["passedSamples"],0)

    def with_age(self, run):
        for name,value in [("start","123"),("join","456"),("body","14,91")]:
            (run/("orders-fixed-"+name)).write_text(value,encoding="utf8")
        with (run/"Owner/localprobe.log").open("a", encoding="utf8") as f:
            f.write("\nFIXED_KIND_SENT fixed-start zhuer 123\nFIXED_KIND_SENT fixed-join zhuer 456\n")
        with (run/"Friend/localprobe.log").open("a", encoding="utf8") as f:
            f.write("\nFIXED_KIND_OK fixed-start zhuer id=123 age=37 corpse=True\n"
                    "FIXED_KIND_OK fixed-join zhuer id=456 age=37 corpse=False\n")

    def test_age_requires_all_three_and_no_credit_for_failed_or_untriggered_runs(self):
        run = self.fixture("older",1,age=True)
        for i,status in enumerate(("PASS","REVIEW","FAIL"),2):
            self.with_age(self.fixture("age"+str(i),i,status,age=True))
        result = self.analyze()
        self.assertEqual(result["live"]["ageRuns"],{"未命中":1,"PASS":1,"REVIEW":1,"FAIL":1})
        self.assertEqual(result["runtime"]["targeted"],1)
        self.assertEqual(list(report.records(self.out/"runtime.csv"))[1]["专项断言次数"],"1")
        self.assertEqual(list(report.records(self.out/"live-age.csv"))[1]["工坊ID"],"101")

    def test_age_diagnostics_do_not_count_as_confirmations(self):
        run = self.fixture("groups8",1,age=True)
        self.with_age(run)
        guest = run/"Friend/localprobe.log"
        status = "FIXED_KIND_STATUS fixed-start id=123 kind=zhuer years=37 corpseDead=True\n"
        original = guest.read_text(encoding="utf8")
        guest.write_text(status + original, encoding="utf8")
        self.assertEqual(self.analyze()["live"]["ageRuns"], {"PASS":1})
        guest.write_text(status + original.rsplit("FIXED_KIND_OK",1)[0], encoding="utf8")
        self.assertEqual(self.analyze()["live"]["ageRuns"], {"FAIL":1})

    def test_age_rejects_wrong_package_age_corpse_and_cross_run_id(self):
        run = self.fixture("groups8",1,age=True)
        self.with_age(run)
        guest = run/"Friend/localprobe.log"
        original = guest.read_text(encoding="utf8")
        for bad in [original.replace("age=37","age=36"),original.replace("corpse=True","corpse=False"),
                    original.replace("456","457"),original.rsplit("FIXED_KIND_OK",1)[0],
                    original+"FIXED_KIND_OK fixed-join zhuer id=456 age=37 corpse=False\n"]:
            guest.write_text(bad,encoding="utf8")
            self.assertEqual(self.analyze()["live"]["ageRuns"],{"FAIL":1})
        guest.write_text(original,encoding="utf8")
        (run/"orders-fixed-body").write_text("X,Y",encoding="utf8")
        self.assertEqual(self.analyze()["live"]["ageRuns"],{"FAIL":1})
        self.with_age(self.fixture("wrong",2))
        self.assertEqual(self.analyze()["live"]["ageRuns"],{"FAIL":2})

    def test_only_same_rendered_order_counts(self):
        text = "ERROR Broken definition: token=unsafe-value\n"
        self.register("groups", 1, "REVIEW", text)
        self.register("rendered", 2, error=text, control=True)
        ctrl = self.register("headless", 3, error=text+"Command line arguments: -Headless\n", control=True)
        self.assertTrue(ctrl.exists())
        result = self.analyze()
        self.assertEqual(result["validControls"], 1)
        self.assertEqual(result["runStates"], {"完成，第三方环境同签名": 1})
        for path in self.out.iterdir():
            export = path.read_text(encoding="utf-8-sig")
            self.assertNotIn("unsafe-value", export)
            self.assertNotIn(str(self.root), export)
        self.packages.reverse()
        self.profile = self.plan/"reverse.txt"
        self.profile.write_text("\n".join(self.packages), encoding="utf8")
        self.register("reordered", 4, error=text, control=True)
        # Invalidate only the matching control; the alternate order remains valid.
        next((self.root/"rendered").glob("*/Owner/output.log")).write_text(text, encoding="utf8")
        self.assertEqual(self.analyze()["runStates"], {"完成，错误待查": 1})
        self.assertEqual(next(report.records(self.out/"errors.csv"))["归因线索"], "其他清单对照同签名")

    def test_related_stack_has_priority_over_shared_header(self):
        text = "ERROR Broken definition\n"
        self.register("groups", 1, "REVIEW", text+"   at RimSphere.Namespace.Class.Method()\n")
        self.register("rendered", 2, error=text, control=True)
        self.assertEqual(self.analyze()["runStates"], {"完成，涉及项目栈": 1})

    def test_patch_registration_alone_keeps_error_for_review(self):
        self.register("groups", 1, "REVIEW",
                      "ERROR ThirdParty.MissingMethodException\n   at External.Plan.Method()\n"
                      "    - PREFIX rimsphere.multiplayer: Verse.SomeMethod <- Boolean RimSphere.Client.Patch:Prefix()\n")
        self.assertEqual(self.analyze()["runStates"], {"完成，错误待查": 1})
        self.assertEqual(next(report.records(self.out/"errors.csv"))["仅补丁登记"], "1")

    def test_missing_marker_or_wrong_folder_never_passes(self):
        run = self.register("groups", 1)
        (run/"Friend/localprobe.log").write_text("WORKSHOP_MANIFEST packs=5\nLAB_PASS\n", encoding="utf8")
        self.folders[2] = "999"
        self.register("groups2", 2)
        self.assertEqual(self.analyze()["runStates"], {"运行未过或缺证": 2})

    def test_dependencies_empty_content_and_missing_dependency(self):
        targets = {"demo": "101", "fixture2": "102"}
        self.assertEqual(evidence.scope("demo", targets, self.mods), "组合")
        self.mods["101"]["deps"] = ["fixture2"]
        self.assertEqual(evidence.scope("demo", targets, self.mods), "单项含前置")
        self.mods["102"]["missing"] = ["missing"]
        self.assertEqual(evidence.scope("demo", targets, self.mods), "单项缺前置")
        self.register("groups", 1, "REVIEW", "ERROR Mod demo did not load any content.\n")
        stats = self.analyze()
        self.assertEqual(stats["individual"], 0)
        self.assertEqual(stats["latestStates"]["引擎报告同名模组空载"], 1)


if __name__ == "__main__":
    unittest.main()
