"""Compose a trial from a frozen inventory, explicit constraints and optionally a list of qualified IDs.

The manifest remains unchanged. Every directory receives a reason in selection.csv.
'qualified' is a test filter, never an inferred incompatibility. Missing requirements,
conflicts and explicit holds apply transitively to all dependents.
"""
import argparse
import collections
from pathlib import Path

from plan import GAME,HARMONY,OUTPUT,listed,writegroup,savejson
from report import save
from supplement import read


def compose(root,out,rules,qualified=None,tag="trial"):
    if not tag or any(x in tag for x in ("..","/","\\")):
        raise ValueError("invalid profile name")
    if out.resolve() in (root.resolve(),(root/"groups").resolve()):
        raise ValueError("keep frozen profiles separate")
    mods=read(root/"manifest.json")
    if set(rules)-{"hold","after","pair","prefer","defer","allowMissing"}:
        raise ValueError("unknown selection rule")
    trial=rules.get("allowMissing",[])
    if not isinstance(trial,list) or any(not isinstance(k,str) or k not in mods or not mods[k]["missing"] for k in trial):
        raise ValueError("allowMissing must list workshop IDs with missing packages in the inventory")
    # Only waive packages absent from the inventory. A dependency dropped by
    # conflict, hold, or qualification must still exclude its dependents.
    allowed={k:sorted(mods[k]["missing"]) for k in trial}
    hold=dict(rules.get("hold",{}))
    for label in rules.get("defer",[]):
        if label not in read(root/"summary.json")["groups"]:
            raise ValueError("unknown deferred group "+label)
        for k in read(root/"groups"/(label+".json"))["targets"]:
            hold.setdefault(k,"本轮跳过原组 "+label)
    prefer=set(rules.get("prefer",[]))
    if set(hold)-mods.keys() or any(not s.strip() for s in hold.values()):
        raise ValueError("missing workshop id or reason")
    if prefer-mods.keys():
        raise ValueError("preference names unknown directory")
    if qualified is not None and (not qualified or set(qualified)-mods.keys()):
        raise ValueError("expected nonempty list of Workshop IDs from this inventory")
    by_package=collections.defaultdict(list)
    for k,m in mods.items():
        by_package[m["package"]].append(k)
    if HARMONY not in by_package:
        raise ValueError("no Harmony installation")
    for a,b in rules.get("after",[]):
        mods[a]["after"].append(mods[b]["package"])
    pairs={}
    for a,b,why in rules.get("pair",[]):
        if a==b or not why.strip() or a not in mods or b not in mods:
            raise ValueError("invalid pair")
        pairs[a,b]=pairs[b,a]=why
    def priority(k):
        return k in prefer,mods[k]["inAll"],mods[k]["native"],k
    # Select one directory for each package. Preserve the requested directory of a
    # duplicate when qualified, otherwise try the other copy if present.
    eligible={k for k in mods if k not in hold and (qualified is None or k in qualified)}
    selected={p:max(avail,key=priority) for p,keys in by_package.items() if (avail:=set(keys)&eligible)}
    reasons={}
    for k,m in mods.items():
        if k in hold:
            reasons[k]="人工暂缓，"+hold[k]
        elif m["missing"] and k not in allowed:
            reasons[k]="本机缺少依赖 "+", ".join(m["missing"])
        elif k not in eligible:
            reasons[k]="不在本轮输入名单"
        elif selected[m["package"]]!=k:
            reasons[k]="包名相同，本轮选择 "+selected[m["package"]]
    available=set(selected.values())-reasons.keys()
    if selected.get(HARMONY) not in available:
        raise ValueError("Harmony must be available")
    reverse=collections.defaultdict(set)
    for k in available:
        for p in mods[k]["deps"]:
            if p not in GAME:
                reverse[selected.get(p)].add(k)
    def dependents(seeds,pool):
        todo=list(seeds)
        result=set()
        while todo:
            k=todo.pop()
            if k in pool and k not in result:
                result.add(k)
                todo.extend(reverse[k])
        return result
    while True:
        missing={k:[p for p in mods[k]["deps"] if p not in GAME and selected.get(p) not in available
                    and p not in allowed.get(k,())] for k in available}
        missing={k:v for k,v in missing.items() if v}
        if not missing:break
        for k,v in missing.items():
            reasons[k]="前置未入选 "+", ".join(v)
            available.remove(k)
    edges=set()
    for k in available:
        for q in mods[k]["conflicts"]:
            if q in GAME:
                raise ValueError(f"{k} conflicts with required expansion {q}")
            if selected.get(q) in available:
                edges.add(tuple(sorted((k,selected[q]))))
    edges|={tuple(sorted((a,b))) for a,b in pairs if a in available and b in available}
    # Branch only on conflicting pairs. Optimize cardinality first, then the
    # explicit tie break and previous choices. Older versions are eligible.
    best=None
    def evaluate(pool):
        return len(pool),len(pool&prefer),sum(int(mods[k]["inAll"]) for k in pool),sum(int(mods[k]["native"]) for k in pool)
    def solve(pool,notes):
        nonlocal best
        if best and len(pool)<best[0][0]:
            return
        edge=next(((a,b) for a,b in sorted(edges) if a in pool and b in pool),None)
        if not edge:
            score=evaluate(pool)
            if not best or score>best[0]:
                best=score,pool,notes
            return
        a,b=edge
        for x,y in ((a,b),(b,a)):
            if mods[x]["package"]==HARMONY:continue
            removed=dependents({x},pool)
            why={k:"前置随 "+x+" 暂缓" for k in removed}
            why[x]="互斥项 "+y+"，"+pairs.get((x,y),"About.xml 声明")
            solve(pool-removed,notes|why)
    solve(available,{})
    if not best:raise ValueError("no viable profile")
    _,chosen,notes=best
    reasons.update(notes)
    if chosen & reasons.keys() or (chosen|reasons.keys())!=mods.keys():
        raise ValueError("candidate audit does not cover the whole inventory")
    out.mkdir(parents=True,exist_ok=True)
    group={mods[k]["package"]:k for k in chosen}
    info=writegroup(out,tag,group,mods,chosen,"trial-only")
    waived={k:allowed[k] for k in sorted(chosen & allowed.keys())}
    if set(info["missing"])!={p for row in waived.values() for p in row} or info["conflicts"] or any(c>1 for c,*_ in info["brokenOrder"]):
        raise ValueError("unresolved hard constraints")
    if waived:
        info["allowMissing"]=waived
        savejson(out/f"{tag}.json",info)
        reasons.update({k:"缺前置试载，缺少 "+", ".join(deps)+"，须复核实际功能" for k,deps in waived.items()})
    save(out/f"{tag}-selection.csv","工坊ID 包名 名称 版本 原分组 入选 依据",
         ([k,m["package"],m["name"],"|".join(m["versions"]),"|".join(m["groups"]),int(k in chosen),
           reasons.get(k,"候选，等待本轮实机结果")] for k,m in mods.items()))
    return info


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--plan",type=Path,default=OUTPUT)
    cli.add_argument("--rules",type=Path)
    cli.add_argument("--out",required=True,type=Path)
    cli.add_argument("--qualified",type=Path)
    cli.add_argument("--defer",nargs="+",default=[],help="defer target groups and their dependents")
    cli.add_argument("--tag",default="trial")
    args=cli.parse_args()
    rules=read(args.rules) if args.rules else {}
    rules["defer"]=rules.get("defer",[])+args.defer
    result=compose(args.plan,args.out,rules,
                   listed(args.qualified) if args.qualified else None,args.tag)
    print(args.tag,"workshop",len(result["workshop"]),"dropped hints",result["brokenOrder"])
