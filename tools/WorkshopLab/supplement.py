"""Produce extra tests and split retries from the original inventory without changing it."""
import argparse
import csv
import json
import re
from pathlib import Path

from plan import GAME, HARMONY, OUTPUT, listed, writegroup

TRANSLATION = re.compile(r"汉化|漢化|简体中文|繁體中文|中文补丁|chinesepack|[.]zh(?:[.]|$)|zhcn|zh[_ -]pack|简中|繁中",re.I)
# These two loadAfter IDs in translated metadata are obsolete/misspelled.
# The target names match. This is a test pairing, not a change to official metadata.
PAIR_HINTS = {
    "rwzh.chinesepack.advancedpowerplus":"meltup.advancedpowerplus",
    "zh.rh2.helldivers.super.apparel":"rh2.helldivers.super.apparel",
}


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


class Batch:
    def __init__(self, root, out):
        self.root, self.out = root, out
        self.mods = read(root/"manifest.json")
        self.out.mkdir(parents=True,exist_ok=True)
        self.by = {m["package"]:k for k,m in sorted(self.mods.items(),key=lambda item:(item[1]["native"],item[0]))}
        self.used = set()

    def closure(self, keys):
        result={}
        for key in keys:
            m=self.mods[key]
            if m["package"] in result and key!=result[m["package"]]:
                raise ValueError("two directories share package " + m["package"])
            result[m["package"]]=key
        todo=[HARMONY]+[q for k in keys for q in self.mods[k]["deps"]]
        while todo:
            p=todo.pop()
            if p not in result and p in self.by:
                result[p]=self.by[p]
                todo.extend(self.mods[self.by[p]]["deps"])
        return result

    def emit(self,name,keys,kind):
        if not keys:
            return
        group=self.closure(keys)
        record=writegroup(self.out,name,group,self.mods,keys,kind)
        self.used.update(keys)
        print(name,kind,len(keys),"targets",len(group),"workshop items",len(record["missing"]),"hard gaps",len(record["conflicts"]),"conflicts")
        return record

    def bisect(self,profile,count):
        # Use the exact directory mapping in the paired JSON where available.
        original=profile.with_suffix(".json")
        if original.is_file():
            base=read(original)
            ids=base["targets"]
        else:
            selected=listed(profile)
            ids=[s if s in self.mods else self.by[s] for s in sorted(selected) if s not in GAME]
        if not ids or any(k not in self.mods for k in ids):
            raise ValueError("empty or unknown target set")
        targets=sorted(set(ids))
        step=max(1,-(-len(targets)//count))
        for i in range(0,len(targets),step):
            part=targets[i:i+step]
            self.emit(f"{profile.stem}-{i//step+1:02d}",part,"retry")
        if not set(targets) <= self.used:
            raise ValueError("missed at least one target")

    def extras(self):
        notes=[]
        pairs=set()
        for key,m in self.mods.items():
            if not TRANSLATION.search(m["name"]+" "+m["package"]):
                continue
            hints=set(m["after"]+m["forceAfter"]+m["deps"])-set(GAME)-{HARMONY}
            extra=PAIR_HINTS.get(m["package"])
            if extra in self.by:
                hints.add(extra)
                if extra not in m["after"]:
                    m["after"].append(extra)
            origins={p:self.by[p] for p in hints if p in self.by}
            if not origins:
                status="缺同名原包或需人工核对" if hints else "无指定原包"
                notes.append([key,m["package"],"","","",status,"|".join(sorted(hints))])
            for p,k in sorted(origins.items()):
                overlap=sorted(set(m["groups"]) & set(self.mods[k]["groups"]))
                same=bool(overlap) and p!=extra
                if not same:
                    pairs.update([k,key])
                status="原计划同组" if same else "建议补测"
                if p==extra:
                    status+="（按原名推断）"
                notes.append([key,m["package"],k,p,"|".join(overlap),status,"|".join(sorted(hints))])
        with (self.out/"translations.csv").open("w",encoding="utf-8-sig",newline="") as handle:
            writer=csv.writer(handle)
            writer.writerow(["工坊ID","汉化包","原包工坊ID","原包","同组编号","配对说明","顺序或依赖提示"])
            writer.writerows(notes)
        self.emit("T01",pairs,"translation-pairs")
        for key,m in self.mods.items():
            if m["missing"]:
                self.emit("M"+key,[key],"missing-dependency-alone")
            if m["duplicates"]:
                self.emit("D"+key,[key],"duplicate-alone")
        unique={tuple(sorted((m["package"],q))) for m in self.mods.values() for q in m["localConflicts"]}
        for i,(p,q) in enumerate(sorted(unique),1):
            self.emit(f"C{i:02d}a",[self.by[p]],"conflict-counterpart-alone")
            self.emit(f"C{i:02d}b",[self.by[q]],"conflict-counterpart-alone")


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--plan",type=Path,default=OUTPUT)
    cli.add_argument("--out",type=Path)
    cli.add_argument("--split",type=Path,help="one group .txt with paired JSON or raw ID list")
    cli.add_argument("--parts",type=int,default=2,help="number of approximate parts, e.g. 10000 for singles")
    opt=cli.parse_args()
    if opt.parts<1:
        cli.error("parts must be positive")
    output=opt.out or opt.plan/("extra" if not opt.split else "retries")
    batch=Batch(opt.plan,output)
    if opt.split:
        batch.bisect(opt.split,opt.parts)
    else:
        batch.extras()
