"""Audit isolated runs against the exact Workshop folder, both manifests and Probe.ps1.
Inputs are read only. No Workshop code is loaded. Python 3.10+.
"""
import argparse
import collections
import csv
import json
import re
from pathlib import Path

BASE = Path(__file__).resolve().parents[2] / "obj/compat19"
COLUMNS = ["PackageId", "Folder", "Defs", "Assemblies", "Fingerprint"]
GAME = "ludeon.rimworld"
INFRA = {GAME,"brrainz.harmony","rimsphere.multiplayer","rimsphere.localprobe"}
STAMP = re.compile(r"^(?:\[?\d\d:\d\d:\d\d(?:[.]\d+)?\]?\s+)?(ERROR|WARN|INFO|DEBUG|TRACE|FATAL)\b")
TRACE = re.compile(r"(?<![\w.])RimSphere[.](?!multiplayer\b|localprobe\b)[A-Za-z_]\w*")
EXCEPTION = re.compile(r"^(?:Unhandled exception|Fatal error|[a-zA-Z0-9.]+Exception:)")
PROBE_ERROR = re.compile(r"\b(?:LAB_FAIL|SINGLE FAIL)\b")
PROBE_PASS = re.compile(r"\bLAB_PASS\b")
DUPLICATE = "Tried loading mod with the same packageId multiple times: Aoba.DeadManSwitch.Core. Ignoring the duplicates."
AUTO_RE = re.compile(r"(?i)\b(?:password|token|api[_-]?key|secret|authorization|cookie|bearer)\s*[:= ]\s*\S+")


def data(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def records(path, sep=","):
    with path.open(encoding="utf-8-sig", newline="") as handle:
        yield from csv.DictReader(handle, delimiter=sep)


def save(path, header, rows):
    with path.open("w", encoding="utf-8-sig", newline="") as handle:
        writer = csv.writer(handle)
        writer.writerow(header.split())
        for row in rows:
            if len(row) != len(header.split()):
                raise ValueError(f"missing or additional values in {path.name}")
            writer.writerow([("'" + item if isinstance(item,str) and item.startswith(("=", "+", "-", "@")) else item) for item in row])


def lines(path):
    if path.is_file():
        with path.open("rb") as stream:
            for line in stream:
                try:
                    yield line.decode("utf-8-sig").rstrip()
                except UnicodeDecodeError:
                    yield line.decode("gb18030",errors="replace").rstrip()


def scrub(s):
    # Reports contain shortened diagnostics. Keep original unredacted traces in their source logs.
    s = re.sub(r"(?i)\b(?:https?|steam)://\S+", "<URL>", s)
    s = re.sub(r"(?i)[a-z]:[\\/]users[\\/][^ \\/]+", "<home>", s)
    s = re.sub(r"\b(?:steam_)?7656119\d{10}\b", "<steam-id>", s)
    s = re.sub(r"\b(?:\d{1,3}\.){3}\d{1,3}(?::\d+)?\b", "<address>", s)
    return AUTO_RE.sub("<redacted>", s)


def collect_errors(path, probe=False):
    start = None
    for n, line in enumerate(lines(path),1):
        mark = STAMP.match(line)
        # Unprefixed exceptions inside a Unity ERROR block belong to the
        # preceding header and its stack, including delayed namespace frames.
        split = bool(mark) or probe
        if start is not None and split:
            yield start,related," | ".join(trace)[:1400]
            start = None
        if ((probe and PROBE_ERROR.search(line)) or
            (mark and mark.group(1) in ("ERROR","FATAL")) or
            (start is None and EXCEPTION.match(line))):
            start,related,trace = n,False,[]
        if start is not None:
            related |= bool(TRACE.search(line))
            if line.strip() and len(trace)<8:
                trace.append(scrub(line.strip())[:400])
    if start is not None:
        yield start,related," | ".join(trace)[:1400]


def resolve(name, base):
    path = Path(name)
    return path if path.is_absolute() or path.exists() else base / path


def read_side(path):
    source = path / "workshop.tsv"
    table, issues = [], []
    if source.is_file():
        with source.open(encoding="utf-8-sig",newline="") as handle:
            reader = csv.reader(handle,delimiter="\t")
            if next(reader,[]) != COLUMNS:
                issues.append("TSV 表头不符")
            else:
                for n,row in enumerate(reader,2):
                    if (len(row)!=len(COLUMNS) or not row[0] or not row[1] or
                        not all(x.isdigit() for x in row[2:4]) or not re.fullmatch("[0-9a-fA-F]{64}",row[4])):
                        issues.append(f"TSV 第{n}行残缺")
                        continue
                    table.append((row[0].strip().lower(),*row[1:]))
    if not table:
        issues.append("未取得加载清单")
    if len({r[0] for r in table})!=len(table):
        issues.append("清单包名重复")
    log = path / "localprobe.log"
    runtime = path / "output.log"
    if not runtime.is_file() or not runtime.stat().st_size:
        issues.append("缺少引擎日志")
    if not log.is_file() or not log.stat().st_size:
        issues.append("缺少探针日志")
    passed = failed = False
    for line in lines(log):
        passed |= bool(PROBE_PASS.search(line))
        failed |= bool(PROBE_ERROR.search(line))
    if failed:
        issues.append("探针标记失败")
    return table, passed, issues


def _declared(package, known):
    # A literal package ID has priority over a generated Steam selector.
    base = package.removesuffix("_steam")
    return base if package not in known and base in known and not base.endswith("_steam") else package


def _mapping(profile, inventory, names, notes):
    mapping = {}
    if profile.with_suffix(".json").is_file():
        mapping = {p.lower():str(k) for p,k in data(profile.with_suffix(".json")).get("workshop", {}).items()}
    if profile.with_suffix(".ids").is_file():
        ids = names(profile.with_suffix(".ids"))
        if mapping:
            if set(mapping.values()) != set(ids):
                notes.append("工坊映射和目录表不一致")
            return mapping
        for key in ids:
            if key in inventory:
                p = inventory[key]["package"]
                if p in mapping and key != mapping[p]:
                    notes.append("同名包目录映射冲突 "+p)
                    mapping[p] = ""
                else:
                    mapping[p] = key
    return mapping


def _original_group(profile, packages, inventory, names, notes):
    # A replay like recover/G11-steam.txt may have no sidecar of its own.
    # Only reuse a named original with the exact same ordered list, and never
    # infer the intended ID from the evidence being verified (workshop.tsv).
    if not profile.is_file() or not profile.stem.endswith("-steam"):
        return {}
    original = profile.stem.removesuffix("-steam") + ".txt"
    dirs = [profile.parent]
    if profile.parent.name == "recover":
        dirs += [profile.parent.parent/"groups", profile.parent.parent/"fresh/groups"]
    mapping = {}
    for parent in dirs:
        src = parent/original
        if not src.is_file() or names(src) != packages:
            continue
        for p,k in _mapping(src, inventory, names, notes).items():
            if p in mapping and mapping[p] != k:
                notes.append("原清单目录映射冲突 "+p)
                mapping[p] = ""
            else:
                mapping[p] = k
    return mapping


def observed_packages(inventory, targets, actual):
    """Keep the requested selector intact, and list unexpected folders separately."""
    by_folder = {item["workshopId"]:key for key,item in inventory.items()}
    observed = {key:p for p,key in targets.items()}
    for side in actual:
        for p, parts in side.items():
            key = by_folder.get(parts[0])
            if key is not None and p in (inventory[key]["package"], inventory[key]["package"]+"_steam"):
                observed.setdefault(key, p)
    return observed


def expected(profile, run, inventory):
    source = run / "workshop.txt"
    notes = []
    def names(path):
        return [s.strip().lower() for s in lines(path) if s.strip()]
    requested = names(profile) if profile.is_file() else []
    if source.is_file():
        snapshot = names(source)
        if requested and requested != snapshot:
            notes.append("运行目录副本和登记清单不同")
        requested = snapshot
    if not requested:
        notes.append("缺少请求清单")
    mapping = _mapping(profile, inventory, names, notes)
    match = collections.defaultdict(list)
    for key,m in inventory.items():
        match[m["package"]].append(key)
    declared = [_declared(p, match) for p in requested]
    if declared != requested and not mapping and not notes:
        mapping = _original_group(profile, declared, inventory, names, notes)
    targets = {}
    for p,base in zip(requested, declared):
        if p==GAME or p.startswith(GAME+".") or p in {"rimsphere.multiplayer","rimsphere.localprobe","rimsphere.example.buildingsetting"}:
            continue
        if p != base and p in mapping and base in mapping and mapping[p] != mapping[base]:
            notes.append("同名包目录映射冲突 "+p)
        elif p in mapping or base in mapping:
            key = mapping[p] if p in mapping else mapping[base]
            if key not in inventory or inventory[key]["package"] != base:
                notes.append("无效工坊映射 "+p)
            else:
                targets[p]=key
        elif len(match[base]) == 1:
            targets[p]=match[base][0]
        elif len(match[base]) > 1:
            notes.append("同名包未指定目录 "+p)
        else:
            notes.append("计划外包 "+p)
    if len(set(targets.values())) != len(targets):
        notes.append("同一工坊目录多次请求")
    return requested,targets,notes


def report(index, plan, out):
    inventory = data(plan/"manifest.json")
    out.mkdir(parents=True,exist_ok=True)
    evidence = {key:[] for key in inventory}
    runs, observations, errors = [],[],[]
    kinds = collections.Counter()
    indices = [index] if isinstance(index,Path) else index
    index_rows = [(src,row) for src in indices for row in records(src)]
    for seq,(source,reg) in enumerate(index_rows,1):
        if not {"Run","List","Scenario","Status"}.issubset(reg):
            raise ValueError("expected CSV columns Run,List,Scenario,Status")
        if not reg.get("Run") or not reg.get("List"):
            raise ValueError(f"missing run or list on line {seq+1}")
        run = resolve(reg["Run"],source.parent)
        profile = resolve(reg["List"],source.parent)
        scenario = reg["Scenario"] or ""
        script = (reg["Status"] or "").upper().strip()
        requested,targets,issues = expected(profile,run,inventory)
        results = {}
        error_count = related = duplicate = 0
        for side in ("Owner","Friend"):
            folder = run/side
            table, passed, problems = read_side(folder)
            results[side] = (table,passed)
            issues.extend(f"{side} {m}" for m in problems)
            for filename in ("output.log","localprobe.log"):
                for line,hit,context in collect_errors(folder/filename,filename=="localprobe.log"):
                    error_count += 1
                    related += int(hit)
                    known = not hit and DUPLICATE in context
                    duplicate += int(known)
                    errors.append([seq,run.name,profile.stem,scenario,script,side,filename,line,int(hit),int(known),context])
        owner,opass = results["Owner"]
        friend,fpass = results["Friend"]
        same = bool(owner and owner==friend)
        if not same:
            issues.append("双端清单不一致或缺失")
        if not fpass:
            issues.append("客机未通过")
        actual = []
        for side in (owner,friend):
            by_package = {r[0]:r[1:] for r in side}
            if any(p not in by_package for p in requested):
                issues.append("请求包未全部加载")
            if by_package and not INFRA.issubset(by_package):
                issues.append("缺少本体、Harmony、联机或探针")
            if by_package and set(by_package) - set(requested) - INFRA:
                issues.append("加载了清单外包")
            actual.append(by_package)
        for p,k in targets.items():
            if any(p in side and side[p][0]!=inventory[k]["workshopId"] for side in actual):
                issues.append("请求的工坊目录与实载不符 "+p)
        if not targets:
            issues.append("无对应的工坊目标")
        if related:
            issues.append("错误堆栈涉及 RimSphere，需归因")
        if script not in ("PASS","REVIEW"):
            issues.append("运行器未通过")
        if issues:
            verdict="FAIL"
        elif script=="REVIEW" or error_count>duplicate:
            verdict="REVIEW"
        else:
            verdict="PASS"
        kinds[verdict] += 1
        runs.append([seq,run.name,profile.stem,scenario,script,verdict,len(targets),len(owner),len(friend),
                     int(opass),int(fpass),int(same),error_count,related,duplicate," | ".join(dict.fromkeys(issues)),
                     reg.get("SHA256",""),reg.get("Network",""),reg.get("Seconds",""),scrub(reg.get("Reason") or "")[:750]])
        # Count the actual directory even when a duplicate resolved to the *other* item.
        observed = observed_packages(inventory,targets,actual)
        for k,p in sorted(observed.items()):
            m=inventory[k]
            requested_item = targets.get(p)==k
            a,b=(side.get(p,("", "", "", "")) for side in actual)
            aok,bok=a[0]==m["workshopId"],b[0]==m["workshopId"]
            match=aok and bok and a==b
            item_result=verdict if requested_item and match else "FAIL"
            observations.append([seq,run.name,profile.stem,scenario,k,p,int(requested_item),*a,*b,int(match),item_result])
            evidence[k].append((seq,requested_item,aok,bok,match,item_result))
    coverage = []
    state_counts = collections.Counter()
    retry, review = [],[]
    for key,m in inventory.items():
        seen = evidence[key]
        flags = [sum(r[i] for r in seen) for i in range(1,5)]
        clean = [r[0] for r in seen if r[-1]=="PASS"]
        check = [r[0] for r in seen if r[-1]=="REVIEW"]
        state = ("双端探针通过" if clean else "双端探针完成，错误待归因" if check else
                 "双端清单一致，场景未通过" if flags[3] else
                 "至少一端实载，未验证一致" if flags[1] or flags[2] else
                 "已安排，未证实加载" if flags[0] else "尚未运行")
        if not clean and not check:
            retry.append(key)
        if check and not clean:
            review.append(key)
        state_counts[state]+=1
        coverage.append([key,m["package"],m["name"],"|".join(m["versions"]),m["kind"],"|".join(m["targetGroups"]),
                         "|".join(m["missing"]),"|".join(m["duplicates"]),"|".join(m["localConflicts"]),int(m["inAll"]),
                         *flags,len(clean),len(check),state,",".join(str(r[0]) for r in seen),
                         seen[-1][-1] if seen else "",",".join(map(str,clean)),",".join(map(str,check))])
    save(out/"coverage.csv","工坊ID 包名 原名 声明版本 分组类别 目标组 缺前置 同包目录 声明冲突 同装候选 请求次数 房主实载 客机实载 同场一致 通过次数 待审次数 最佳场景结果 所有运行编号 最近结果 通过编号 待审编号",coverage)
    save(out/"runs.csv","编号 运行目录 清单 场景 脚本状态 复核结果 请求工坊数 房主含本体 客机含本体 房主LAB_PASS 客机LAB_PASS 清单全等 错误数 含RimSphere 已知重名 错误或缺证 构建SHA256 网络 耗时秒 原因",runs)
    save(out/"observations.csv","编号 运行目录 清单 场景 工坊ID 包名 请求该目录 房主目录 房主Defs 房主Assemblies 房主Fingerprint 客机目录 客机Defs 客机Assemblies 客机Fingerprint 单项一致 复核结果",observations)
    save(out/"errors.csv","编号 运行目录 清单 场景 脚本状态 端 日志 行号 含RimSphere 已知重名 摘要",errors)
    for target,ids in [("retry",retry),("review",review)]:
        (out/(target+".ids")).write_text("".join(s+"\n" for s in ids),encoding="utf8")
    summary = dict(inventory=len(inventory),runs=len(runs),verdicts=dict(kinds),states=dict(state_counts),
                   requested=sum(any(r[1] for r in e) for e in evidence.values()),
                   ownerLoaded=sum(any(r[2] for r in e) for e in evidence.values()),
                   friendLoaded=sum(any(r[3] for r in e) for e in evidence.values()),
                   paired=sum(any(r[4] for r in e) for e in evidence.values()),
                   errors=len(errors),rimSphereTrace=sum(r[-3] for r in errors),duplicate=sum(r[-2] for r in errors),
                   retry=len(retry),review=len(review))
    (out/"summary.json").write_text(json.dumps(summary,indent=2,ensure_ascii=False)+"\n",encoding="utf8")
    description = ["# 工坊双端实测记录","",
                  f"登记 {len(runs)} 次运行，涉及 {summary['requested']} / {len(inventory)} 个工坊目录。同一场景双端实载目录、定义和程序集指纹一致的有 {summary['paired']} 个。",
                  "","|每个工坊目录取得的最佳证据|数量|","|---|---:|"]
    description.extend(f"|{key}|{count}|" for key,count in state_counts.items())
    description.extend(["",f"共提取 {len(errors)} 条错误，其中 {summary['rimSphereTrace']} 条含 RimSphere 命名空间。调用栈命中只能用于定位，归因需要对照试验。",
                        f"其中 {summary['duplicate']} 条为 Aoba.DeadManSwitch.Core 在工坊扫描阶段的已知重名错误。按 Probe.ps1 单独记录，只有实际加载目录和请求相符时才保留通过结果。",
                        "","按文件查看逐项目录与最近结果 [coverage.csv](coverage.csv)、各次运行 [runs.csv](runs.csv)、双端实际清单 [observations.csv](observations.csv)、错误定位 [errors.csv](errors.csv)。",
                        "","房主和客机 LAB_PASS 分开记录。按照 Probe.ps1，运行器须完成场景断言且客机有 LAB_PASS，两端实际清单、顺序和目录均匹配后才计入通过或待审。单端或缺证运行保留原始状态。",
                        "","定义指纹包含定义类型与名称、程序集模块 ID。相同指纹不能证明所有 XML 字段、图形资源或玩法行为一致。组内通过仅覆盖当次场景，仍须检查最近失败与对照记录。",
                        "","retry.ids 列出未找到完成证据的目录，review.ids 列出完成但尚无干净运行的目录。"])
    (out/"report.md").write_text("\n".join(description)+"\n",encoding="utf8")
    return summary


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("index",type=Path,nargs="+",help="One or more CSV files with Run,List,Scenario,Status")
    cli.add_argument("--plan",type=Path,default=BASE/"plan")
    cli.add_argument("--out",type=Path,default=BASE/"report")
    args=cli.parse_args()
    print(json.dumps(report(args.index,args.plan,args.out),ensure_ascii=False,indent=2))
