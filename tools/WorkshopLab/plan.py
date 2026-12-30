"""RimWorld 1.7 workshop test planner. Only reads Workshop. Python 3.10+."""
import argparse
import collections
import csv
import heapq
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path
from functools import lru_cache

VERSION = (1, 7)
HARMONY = "brrainz.harmony"
CORE = "ludeon.rimworld"
GAME = [CORE] + [CORE + "." + dlc for dlc in ("royalty", "ideology", "biotech", "anomaly", "odyssey")]
TOOL = Path(__file__).resolve().parent
SOURCE = Path("D:/SteamLibrary/steamapps/workshop/content/294100")
OUTPUT = TOOL.parents[1] / "obj/compat19/plan"


def lower(s):
    return (s or "").strip().casefold()


def child(node, name):
    return next((e for e in node if lower(e.tag) == name), None) if node is not None else None


def field(node, name):
    e = child(node, name)
    return (e.text or "").strip() if e is not None else ""


def version(s):
    m = re.fullmatch(r'v?(\d+)\.(\d+)(?:\.\d+)*', lower(s))
    return tuple(map(int, m.groups())) if m else ()


def values(node):
    return [lower(e.text) for e in node if lower(e.text)] if node is not None else []


def selected(about, name, versions):
    variants = child(about, name + "byversion")
    if variants is not None:
        choices = {version(e.tag): e for e in reversed(variants)}
        if VERSION in choices:
            return choices[VERSION]
        fallback = max((v for v in versions if v < VERSION), default=None)
        if VERSION not in versions and fallback in choices:
            return choices[fallback]
    return child(about, name)


def folders(root):
    """Candidate folders only. Actual optional folder activation is owned by the game."""
    cfg = root / "LoadFolders.xml"
    if cfg.is_file():
        table = {lower(e.tag): e for e in ET.parse(cfg).getroot()}
        best = max((v for v in table if version(v) and version(v) <= VERSION), key=version, default="default")
        if best in table:
            return [t.text.strip().strip("/\\") or "." for t in table[best] if t.text]
    subdirs = [p.name for p in root.iterdir() if p.is_dir()]
    best = max((s for s in subdirs if version(s) and version(s) <= VERSION), key=version, default=None)
    return ["."] + [s for s in subdirs if lower(s) == "common" or s == best]


def read_mod(root, wsid):
    about = ET.parse(root / "About/About.xml").getroot()
    package = lower(field(about, "packageid"))
    if not package:
        raise ValueError("missing packageId")
    versions = values(child(about, "supportedversions"))
    vs = set(filter(None, map(version, versions)))
    def items(label):
        return selected(about, label, vs)
    dependencies = items("moddependencies")
    deps = [lower(field(d, "packageid")) for d in dependencies] if dependencies is not None else []
    candidates = folders(root)
    warnings = []
    dlls, assets = [], False
    for s in candidates:
        p = (root / s).resolve()
        if not p.is_relative_to(root.resolve()):
            warnings.append("outside path " + s)
            continue
        if not p.is_dir():
            continue
        asm = p / "Assemblies"
        if asm.is_dir():
            dlls += [f.name for f in asm.glob("*.dll")]
        assets |= (p / "Textures").is_dir() or (p / "Assets.zip").exists()
    return dict(id=wsid, workshopId=wsid.split("/")[0], package=package, name=field(about, "name"),
                versions=versions, native=VERSION in vs, folders=candidates, dlls=sorted(dlls), assets=assets,
                deps=sorted(set(filter(None, deps))), after=values(items("loadafter")),
                before=values(items("loadbefore")), forceAfter=values(items("forceloadafter")),
                forceBefore=values(items("forceloadbefore")), conflicts=values(items("incompatiblewith")),
                warnings=warnings, groups=[], targetGroups=[])


def inventory(ws):
    records, errors = {}, {}
    for d in sorted(ws.iterdir()):
        if not d.is_dir():
            continue
        about = d / "About/About.xml"
        roots = [d] if about.is_file() else [f.parent.parent for f in d.rglob("About/About.xml")]
        if not roots:
            errors[d.name] = "About/About.xml not found"
        for root in roots:
            key = root.relative_to(ws).as_posix()
            try:
                records[key] = read_mod(root, key)
            except (ET.ParseError, OSError, ValueError) as error:
                errors[key] = str(error)
    return records, errors


def order(group, mods):
    """Topological sort, including missing order hints only when their targets are present."""
    nodes = set(group) | set(GAME)
    outgoing = {p: set() for p in nodes}
    incoming = {p: set() for p in nodes}
    costs = {}
    def edge(a, b, cost):
        if a == b or a not in nodes or b not in nodes:
            return
        outgoing[a].add(b)
        incoming[b].add(a)
        costs[a, b] = max(costs.get((a,b), 0), cost)
    for a,b in zip([HARMONY] + GAME, GAME):
        edge(a,b,5)
    for p in sorted(group):
        m = mods[group[p]]
        for k,c in (("deps",3), ("after",1), ("forceAfter",4)):
            for q in m[k]:
                edge(q,p,c)
        for k,c in (("before",1), ("forceBefore",4)):
            for q in m[k]:
                edge(p,q,c)
    # A ready unrelated package must not jump ahead of Core while Core is
    # waiting for e.g. a loader or its prerequisite. Give the transitive
    # predecessors of Core the first slots, then Core and the installed DLC.
    pre_core, todo = set(), list(incoming[CORE])
    while todo:
        node = todo.pop()
        if node in pre_core or node in GAME:
            continue
        pre_core.add(node)
        todo.extend(incoming[node])
    rank = {p:i for i,p in enumerate(GAME)}
    rank.update({p:-1 for p in pre_core})
    rank[HARMONY] = -2
    rank.update({p:-3 for p in incoming[HARMONY] if p in pre_core})
    def priority(p):
        return rank.get(p, 999), p
    available = [priority(p) for p in nodes if not incoming[p]]
    heapq.heapify(available)
    dropped, result = [], []
    while nodes:
        if not available:
            # Only discard a constraint if a return path exists, i.e. on an actual cycle.
            def cyclic(a,b):
                seen, todo = set(), [b]
                while todo:
                    x = todo.pop()
                    if x == a:
                        return True
                    if x not in seen:
                        seen.add(x)
                        todo.extend(outgoing[x] - seen)
                return False
            cost,a,b = next(e for e in sorted((costs[a,b],a,b) for b in nodes for a in incoming[b]) if cyclic(e[1],e[2]))
            dropped.append([cost,a,b])
            outgoing[a].remove(b)
            incoming[b].remove(a)
            if not incoming[b]:
                heapq.heappush(available, priority(b))
            continue
        p = heapq.heappop(available)[1]
        nodes.remove(p)
        result.append(p)
        for q in outgoing[p]:
            incoming[q].remove(p)
            if not incoming[q]:
                heapq.heappush(available, priority(q))
    return result, dropped


def savejson(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf8")


def writegroup(out, name, group, mods, targets, label):
    ordered,dropped = order(group, mods)
    workshop = {p: group[p] for p in ordered if p in group}
    info = dict(group=name, kind=label, workshop=workshop, targets=sorted(targets),
                missing=sorted({dep for k in workshop.values() for dep in mods[k]["deps"] if dep not in ordered}),
                conflicts=sorted({tuple(sorted((p,q))) for p,k in workshop.items() for q in mods[k]["conflicts"] if q in ordered}),
                brokenOrder=dropped)
    for ext,rows in [("txt",ordered), ("ids",workshop.values())]:
        (out / f"{name}.{ext}").write_text("".join(s + "\n" for s in rows), encoding="utf8")
    savejson(out / f"{name}.json", info)
    return info


def listed(filename):
    if not filename:
        return set()
    return set(filter(None,[lower(s) for s in Path(filename).read_text(encoding="utf-8-sig").splitlines() if not s.startswith("#")]))


def reorder(root, out):
    """Recompute order from a frozen inventory, retaining original group membership."""
    if root.resolve()==out.resolve():
        raise ValueError("provide a separate output directory")
    def read(path):
        return json.loads(path.read_text(encoding="utf-8-sig"))
    summary=read(root/"summary.json")
    mods=read(root/"manifest.json")
    (out/"groups").mkdir(parents=True,exist_ok=True)
    audit=[]
    for label in summary["groups"] + ["all","all-raw"]:
        group = Path("groups") if label in summary["groups"] else Path(".")
        info=read(root/group/(label+".json"))
        old=(root/group/(label+".txt")).read_text(encoding="utf-8-sig").splitlines()
        fresh=writegroup(out/group,label,info["workshop"],mods,info["targets"],info["kind"])
        now=(out/group/(label+".txt")).read_text(encoding="utf-8-sig").splitlines()
        if fresh["workshop"]!=info["workshop"] or sorted(old)!=sorted(now):
            raise RuntimeError("membership changed "+label)
        before=now[:now.index(CORE)]
        entries={p for p in before if p==HARMONY or CORE in mods[info["workshop"][p]]["before"]+
                 mods[info["workshop"][p]]["forceBefore"]}
        audit.append(dict(group=label,before=old.index(CORE),after=now.index(CORE),
                          changed=old!=now,preCore=before,indirect=sorted(set(before)-entries),
                          membershipUnchanged=True,brokenOrder=fresh["brokenOrder"]))
        print(label,old.index(CORE),"->",now.index(CORE),"changed",old!=now,"indirect",sorted(set(before)-entries))
    savejson(out/"order-audit.json",audit)
    for name in ("summary.json","manifest.json","manifest.csv"):
        (out/name).write_bytes((root/name).read_bytes())


def plan(ws, out, size, only=None, exclude=None):
    mods, errors = inventory(ws)
    groups = out / "groups"
    groups.mkdir(parents=True, exist_ok=True)
    blacklist = listed(exclude)
    wanted = listed(only)
    available = set(mods) | {m["package"] for m in mods.values()} | set(GAME)
    unknown = sorted((blacklist | wanted) - available)
    if unknown:
        raise ValueError("unknown package or Workshop ID: " + ", ".join(unknown))
    bypkg = collections.defaultdict(list)
    for k,m in mods.items():
        if k not in blacklist and m["package"] not in blacklist:
            bypkg[m["package"]].append(k)
    def primary(k):
        return (mods[k]["native"], k)
    chosen = {p:max(keys,key=primary) for p,keys in bypkg.items()}
    if HARMONY not in chosen:
        raise ValueError("Harmony missing from Workshop")
    candidates = {k for ids in bypkg.values() for k in ids if not only or k in wanted or mods[k]["package"] in wanted}
    if only and not candidates:
        raise ValueError("empty retry selection")
    @lru_cache(None)
    def closure(key):
        result, gaps, todo = {}, set(), [HARMONY, mods[key]["package"]]
        while todo:
            p = todo.pop()
            if p in GAME or p in result:
                continue
            k = key if p == mods[key]["package"] else chosen.get(p)
            if k is None:
                gaps.add(p)
                continue
            result[p] = k
            todo.extend(mods[k]["deps"])
        return result, sorted(gaps)
    def compatible(g,r):
        if any(p in g and g[p]!=k for p,k in r.items()):
            return False
        merged = g | r
        return not any(q in merged or q in GAME for k in merged.values() for q in mods[k]["conflicts"])
    for k,m in mods.items():
        req, gaps = closure(k)
        m["missing"] = gaps
        m["duplicates"] = sorted(set(bypkg[m["package"]]) - {k})
        m["localConflicts"] = sorted(set(m["conflicts"]) & set(chosen))
        m["excluded"] = k in blacklist or m["package"] in blacklist
        m["kind"] = ("missing" if gaps else "selfConflict" if not compatible({},req) else
                     "legacyDll" if any(not mods[x]["native"] and mods[x]["dlls"] for x in req.values()) else
                     "legacy" if any(not mods[x]["native"] for x in req.values()) else "native")
    counts = collections.Counter(p for k in candidates for p in closure(k)[0])
    def priority(k):
        m = mods[k]
        return (-counts[m["package"]], not m["native"], k)
    raw, complete = {}, {}
    for k in sorted(candidates,key=priority):
        req, gaps = closure(k)
        if not gaps and compatible(complete,req):
            complete.update(req)
        for p,j in req.items():
            raw[p] = chosen.get(p,j) if not only else raw.get(p,j)
    writegroup(out,"all",complete,mods,candidates & set(complete.values()),"compatible-candidate")
    writegroup(out,"all-raw",raw,mods,candidates & set(raw.values()),"unique-including-conflicts")
    # Group primarily by executable compatibility, then by dependency overlap and asset load.
    batch = []
    for kind in ("native", "legacy", "legacyDll", "missing", "selfConflict"):
        keys = [k for k in candidates if mods[k]["kind"]==kind]
        if not keys:
            continue
        slots = [({},set()) for _ in range(max(1, -(-len(keys) // size)))] if size > 1 else []
        for k in sorted(keys,key=lambda k:(-len(closure(k)[0]), not mods[k]["assets"],not mods[k]["dlls"], k)):
            req, _ = closure(k)
            related = set(mods[k]["after"] + mods[k]["forceAfter"]) - set(GAME) - {HARMONY}
            def score(item):
                g, targets = item
                shared = (set(req) & set(g)) - {HARMONY}
                return (len(g) + len(targets) + sum(mods[x]["assets"] for x in targets)
                        - 6*len(shared) - 4*len(related & set(g)) - 1000*(k in g.values()))
            choices = [s for s in slots if len(s[1]) < size and len(s[0] | req) <= size+12
                       and compatible(s[0],req)] if size > 1 else []
            if not choices:
                slots.append(({},set()))
                choices = [slots[-1]]
            g, targets = min(choices,key=score)
            targets.add(k)
            g.update(req)
        for g,targets in slots:
            if not targets:
                continue
            name = f"G{len(batch)+1:02d}"
            info = writegroup(groups,name,g,mods,targets,kind)
            for k in g.values():
                mods[k]["groups"].append(name)
            for k in targets:
                mods[k]["targetGroups"].append(name)
            batch.append(info)
            print(name,kind,len(targets),len(g),"missing",len(info["missing"]),"conflicts",len(info["conflicts"]),"order",len(info["brokenOrder"]))
    assert all(len(mods[k]["targetGroups"]) == 1 for k in candidates)
    for k,m in mods.items():
        m["inAll"] = k in complete.values()
    overview = dict(root=str(ws), scanned=len(mods)+len(errors), parsed=len(mods), errors=errors,
                    targets=len(candidates), native=sum(mods[k]["native"] for k in candidates),
                    compatibleCandidate=len(complete), uniqueIncludingConflicts=len(raw),
                    excludedFromAll=sorted(candidates-set(complete.values())),
                    missingPackages=sorted({p for k in candidates for p in mods[k]["missing"]}),
                    duplicatePackages={p:keys for p,keys in bypkg.items() if len(keys)>1},
                    groups=[g["group"] for g in batch])
    savejson(out/"summary.json",overview)
    savejson(out/"manifest.json",mods)
    fields = ("id","package","name","versions","kind","targetGroups","groups","inAll","excluded",
              "deps","missing","duplicates","localConflicts","folders","dlls","warnings")
    with (out/"manifest.csv").open("w",encoding="utf-8-sig",newline="") as f:
        writer = csv.writer(f)
        writer.writerow(fields)
        for m in mods.values():
            writer.writerow(["|".join(m[x]) if isinstance(m[x],list) else m[x] for x in fields])
    print(overview)
    return overview


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--workshop",type=Path,default=SOURCE)
    parser.add_argument("--out",type=Path,default=OUTPUT)
    parser.add_argument("--size",type=int,default=105,help="approximate workshop targets per group")
    parser.add_argument("--only",type=Path,help="retry list, one workshop ID or packageId per line")
    parser.add_argument("--exclude",type=Path,help="omit IDs or package IDs, one per line")
    parser.add_argument("--reorder-from",type=Path,help="reorder an existing plan without regrouping")
    args = parser.parse_args()
    if args.size < 1:
        parser.error("--size must be positive")
    if args.reorder_from:
        reorder(args.reorder_from,args.out)
    else:
        plan(args.workshop,args.out,args.size,args.only,args.exclude)
