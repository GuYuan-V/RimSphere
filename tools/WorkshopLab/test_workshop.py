"""Isolated fixture tests for planning and evidence accounting. No actual game test results."""
import contextlib
import csv
import io
import tempfile
import unittest
from pathlib import Path

import control
import compose
import export_config
import plan
import play_control
import report
import supplement


class WorkshopTests(unittest.TestCase):
    def setUp(self):
        fixture_root = plan.OUTPUT/"synthetic-only"
        fixture_root.mkdir(parents=True,exist_ok=True)
        self.root = Path(tempfile.mkdtemp(dir=fixture_root))
        self.ws = self.root/"fake-workshop"
        self.out = self.root/"plan"
        self.add("100",plan.HARMONY)
        self.add("110","mod.base")
        self.add("111","Mod.Base","1.6")
        self.add("120","test.child",body="""
        <modDependencies><li><packageId>obsolete.x</packageId></li></modDependencies>
        <modDependenciesByVersion><v1.7><li><packageId>MoD.Base</packageId></li></v1.7></modDependenciesByVersion>""")
        self.add("130","test.against",body="<incompatibleWith><li>test.child</li></incompatibleWith>")
        self.add("140","test.missing","1.6",body="""
        <modDependenciesByVersion><v1.6><li><packageId>missing.x</packageId></li></v1.6></modDependenciesByVersion>""")
        self.add("150","test.late",body="<loadAfter><li>test.early</li></loadAfter>")
        self.add("160","test.early")
        self.add("170/other","test.innested")
        self.add("180","test.default","1.6",body="""
        <modDependencies><li><packageId>test.early</packageId></li></modDependencies>
        <modDependenciesByVersion><v1.7/></modDependenciesByVersion>""")
        with contextlib.redirect_stdout(io.StringIO()):
            self.state = plan.plan(self.ws,self.out,6)
        self.inventory=report.data(self.out/"manifest.json")
        self.profile=self.root/"demo.txt"
        self.profile.write_text(plan.HARMONY+"\n"+plan.CORE+"\nmod.base\n",encoding="utf8")
        self.profile.with_suffix(".ids").write_text("100\n110\n",encoding="utf8")
        self.log=self.root/"synthetic.csv"
        self.run=self.root/"run"
        self.rows=[(plan.HARMONY,"100"),(plan.CORE,"Core"),("mod.base","110"),
                   ("rimsphere.multiplayer","RimSphere"),("rimsphere.localprobe","RimSphereLocalProbe")]

    def add(self,key,package,version="1.7",body=""):
        root=self.ws/key/"About"
        root.mkdir(parents=True)
        (root/"About.xml").write_text(f"""<ModMetaData><Name>测试</Name><packageID>{package}</packageID>
          <supportedVersions><li>{version}</li></supportedVersions>{body}</ModMetaData>""",encoding="utf8")

    def test_group_coverage(self):
        self.assertEqual(self.state["targets"],10)
        self.assertEqual(self.inventory["120"]["deps"],["mod.base"])
        self.assertEqual(self.inventory["180"]["deps"],[])
        self.assertEqual(self.state["missingPackages"],["missing.x"])
        self.assertEqual(self.inventory["170/other"]["workshopId"],"170")
        self.assertTrue(all(len(x["targetGroups"])==1 for x in self.inventory.values()))
        self.assertFalse(self.inventory["111"]["inAll"])
        self.assertTrue(self.inventory["110"]["inAll"])
        for label in self.state["groups"]:
            row=report.data(self.out/"groups"/(label+".json"))
            self.assertFalse(row["conflicts"])
            names=list(row["workshop"])
            if "test.child" in names:
                self.assertLess(names.index("mod.base"),names.index("test.child"))
            if "test.early" in names and "test.late" in names:
                self.assertLess(names.index("test.early"),names.index("test.late"))

    def test_trial_only_preserves_missing_dependencies(self):
        out=self.root/"combined"
        source=self.root/"original.xml"
        source.write_text("<ModsConfigData><activeMods></activeMods></ModsConfigData>",encoding="utf8")
        trial=compose.compose(self.out,out,{"allowMissing":["140"]})
        self.assertIn("test.missing",trial["workshop"])
        self.assertEqual(trial["missing"],["missing.x"])
        self.assertEqual(trial["allowMissing"],{"140":["missing.x"]})
        audit=export_config.export(out/"trial.txt",self.out,source,out/"candidate.xml")
        self.assertIn("missing.x"," ".join(audit["warnings"]))
        self.assertEqual(audit["allowMissing"],trial["allowMissing"])
        for ids in [["120"], ["999"], "140"]:
            with self.assertRaises(ValueError):
                compose.compose(self.out,out,{"allowMissing":ids})
        trial["allowMissing"]["140"].append("mod.base")
        plan.savejson(out/"trial.json",trial)
        with self.assertRaises(ValueError):
            export_config.export(out/"trial.txt",self.out,source,out/"invalid.xml")

    def test_quicktest_requires_live_colonists_and_ticks(self):
        profile=self.root/"scenario.txt"
        profile.write_text(plan.CORE+"\n",encoding="utf8")
        config=self.run/"Owner/Config"
        config.mkdir(parents=True,exist_ok=True)
        expected=[plan.CORE, play_control.OBSERVER]
        (config/"ModsConfig.xml").write_text("<ModsConfigData><activeMods>"+"".join(
            "<li>"+p+"</li>" for p in expected)+"</activeMods></ModsConfigData>",encoding="utf8")
        log=self.run/"Owner/output.log"
        init=("INFO Command line arguments: -quicktest\nINFO RimWorld 1.7.5041\n"
              "INFO Save data folder overridden to temp\nINFO Initializing new game with mods:\n"
              +"".join("  - "+p+"\n" for p in expected))
        home="INFO [MapCheck] home=1 colonists=3 tick=31\n"
        advanced="INFO [MapCheck] advanced home=1 colonists=3 tick=151\n"
        def verdict(contents):
            log.write_text(contents,encoding="utf8")
            return play_control.check(self.run,profile,None,0,"process-exit",True)["status"]
        self.assertEqual(verdict(init),"INIT_ONLY")
        self.assertEqual(verdict(init+home),"MAP_ONLY")
        self.assertEqual(verdict(init+home+advanced),"PASS")
        self.assertEqual(verdict(init+home+advanced.replace("151","150")),"MAP_ONLY")
        self.assertEqual(verdict(init+home+advanced.replace("colonists=3","colonists=0")),"MAP_ONLY")
        self.assertEqual(verdict(init+home+advanced+"ERROR Error in GenStep\n"),"GENERATION_ERROR")
        self.assertEqual(verdict(init.replace("-quicktest","-Headless -quicktest")+home+advanced),"INVALID")

    def test_split_closure(self):
        req=self.root/"request.ids"
        req.write_text("120\n130\n",encoding="utf8")
        with contextlib.redirect_stdout(io.StringIO()):
            batch=supplement.Batch(self.out,self.root/"split")
            batch.bisect(req,100)
        self.assertEqual(batch.used,{"120","130"})
        self.assertEqual(list(report.data(self.root/"split/request-01.json")["workshop"]),[plan.HARMONY,"mod.base","test.child"])
        with contextlib.redirect_stdout(io.StringIO()):
            result=plan.plan(self.ws,self.root/"singles",1,req)
        self.assertEqual(len(result["groups"]),2)

    def test_combined_constraints(self):
        out=self.root/"combined"
        raw=compose.compose(self.out,out,{"prefer":["120"],"after":[["160","110"]]})
        self.assertIn("test.child",raw["workshop"])
        self.assertNotIn("test.against",raw["workshop"])
        self.assertNotIn("test.missing",raw["workshop"])
        self.assertLess(list(raw["workshop"]).index("mod.base"),list(raw["workshop"]).index("test.early"))
        chosen=compose.compose(self.out,out,{"hold":{"110":"x","111":"y"}})
        self.assertNotIn("test.child",chosen["workshop"])
        self.assertIn("test.against",chosen["workshop"])
        self.assertEqual(len(list(report.records(out/"trial-selection.csv"))),len(self.inventory))
        restricted=compose.compose(self.out,out,{},{"100","111","120"})
        self.assertEqual(restricted["workshop"]["mod.base"],"111")
        self.assertIn("test.child",restricted["workshop"])
        with self.assertRaises(ValueError):
            compose.compose(self.out,out,{"defer":["not-a-group"]})

    def test_core_precedence_and_reorder(self):
        self.add("190","z.loader",body="""
          <loadBefore><li>Ludeon.RimWorld</li></loadBefore>
          <modDependencies><li><packageId>z.lib</packageId></li></modDependencies>""")
        self.add("191","z.lib")
        self.add("192","a.early.unrelated")
        with contextlib.redirect_stdout(io.StringIO()):
            plan.plan(self.ws,self.root/"orig",10)
            plan.reorder(self.root/"orig",self.root/"sorted")
        packages=(self.root/"sorted/all.txt").read_text(encoding="utf8").splitlines()
        self.assertEqual(packages[:4],[plan.HARMONY,"z.lib","z.loader",plan.CORE])
        self.assertGreater(packages.index("a.early.unrelated"),packages.index(plan.GAME[-1]))
        self.assertTrue(all(x["membershipUnchanged"] for x in report.data(self.root/"sorted/order-audit.json")))

    def test_config_preserves_source_and_rejects_invalid(self):
        source=self.root/"source.xml"
        raw=(b'\xef\xbb\xbf<?xml version="1.0" encoding="utf-8"?>\r\n<ModsConfigData>\r\n'
             b'  <activeMods><li>original.x</li></activeMods>\r\n'
             b'  <!-- keep -->\r\n  <other>ok</other>\r\n</ModsConfigData>\r\n')
        source.write_bytes(raw)
        target=self.root/"candidate.xml"
        export_config.export(self.profile,self.out,source,target)
        self.assertEqual(source.read_bytes(),raw)
        self.assertEqual(target.read_bytes().split(b"</activeMods>")[1],raw.split(b"</activeMods>")[1])
        self.assertIn(b"<li>rimsphere.multiplayer</li>",target.read_bytes())
        with self.assertRaises(ValueError):
            export_config.export(self.profile,self.out,source,source)
        invalid=self.root/"invalid.xml"
        with self.assertRaises(ValueError):
            export_config.export(self.out/"all-raw.txt",self.out,source,invalid)
        self.assertFalse(invalid.exists())

    def side(self,role,rows=None,log="00:01:02 INFO fixture",probe=None):
        p=self.run/role
        p.mkdir(parents=True,exist_ok=True)
        if probe is None:
            probe="LAB_PASS" if role=="Friend" else "host exited"
        (p/"localprobe.log").write_text(probe,encoding="utf8")
        (p/"output.log").write_text(log,encoding="utf8")
        with (p/"workshop.tsv").open("w",encoding="utf8",newline="") as f:
            writer=csv.writer(f,delimiter="\t")
            writer.writerow(report.COLUMNS)
            for name,key in self.rows if rows is None else rows:
                writer.writerow([name,key,"1","0","a"*64])

    def assess(self,status="PASS"):
        with self.log.open("w",encoding="utf8",newline="") as f:
            writer=csv.writer(f)
            writer.writerow(["Run","List","Scenario","Status"])
            writer.writerow([str(self.run),str(self.profile),"TEST",status])
        return report.report(self.log,self.out,self.root/"audit")

    def test_guest_marker_only(self):
        self.side("Owner",log="12:34:56 ERROR "+report.DUPLICATE)
        self.side("Friend")
        result=self.assess()
        self.assertEqual(result["duplicate"],1)
        self.assertEqual(result["verdicts"],{"PASS":1})
        self.assertEqual(result["paired"],2)

    def test_unresolved_duplicate_and_missing(self):
        self.side("Owner")
        self.assertEqual(self.assess()["verdicts"],{"FAIL":1})
        wrong=list(self.rows)
        wrong[2]=("mod.base","111")
        self.side("Owner",wrong)
        self.side("Friend",wrong)
        result=self.assess()
        self.assertEqual(result["verdicts"],{"FAIL":1})
        self.assertEqual(result["states"].get("双端探针通过",0),0)

    def test_error_markers(self):
        self.side("Owner",log="00:01:02 ERROR not in namespace\n00:01:02 INFO RimSphere.Client.X")
        self.side("Friend")
        self.assertEqual(self.assess("REVIEW")["verdicts"],{"REVIEW":1})
        self.side("Friend",log="00:01:02 ERROR issue\n"+" filler\n"*12+" at RimSphere.Client.Replica.Test")
        self.assertEqual(self.assess()["rimSphereTrace"],1)
        self.assertEqual(self.assess()["verdicts"],{"FAIL":1})

    def test_multiline_error_association(self):
        self.side("Friend",log="00:01:02 ERROR Header\nSystem.NullReferenceException: cause\n at RimSphere.Client.Map\n00:01:03 INFO done\nSystem.Exception: another")
        traces=list(report.collect_errors(self.run/"Friend/output.log"))
        self.assertEqual([(n,r) for n,r,_ in traces],[(1,True),(5,False)])
        self.assertEqual(control.signature(traces[0][2]),"Header | System.NullReferenceException: cause")

    def test_control(self):
        self.side("Owner",log="00:01:02 ERROR other 0x123456")
        self.side("Friend",log="00:01:03 ERROR other 0xf\n00:01:03 ERROR second")
        (self.run/"workshop.txt").write_text(self.profile.read_text(encoding="utf8"),encoding="utf8")
        control_dir=self.root/"control"
        config=control_dir/"Owner/Config"
        config.mkdir(parents=True)
        names="".join(f"<li>{p}</li>" for p,_ in self.rows[:3])
        (config/"ModsConfig.xml").write_text("<ModsConfigData><activeMods>"+names+"</activeMods></ModsConfigData>",encoding="utf8")
        (config.parent/"output.log").write_text("INFO RimWorld 1.7.5041\nINFO Save data folder overridden to test\n02:19:02 ERROR other 0xaa",encoding="utf8")
        summary=control.audit(control_dir,self.run,self.profile,0)
        self.assertEqual(summary["signatures"],{"无联机启动可复现同签名":1,"仅双端运行出现，待排查":1})
        self.assertIn("证据不足",control.audit(control_dir,self.run,self.profile,1)["signatures"])


if __name__=="__main__":
    unittest.main(verbosity=2)
