"""复核 WorkshopLab 双端场景和无联机渲染启动记录。只写输出目录，不启动游戏。"""
import argparse
import collections
import hashlib
import json
import re
from pathlib import Path
from xml.etree import ElementTree as ET

from control import signature
from content_evidence import Content, enabled as content_enabled, extra_runs
from live_samples import LiveSamples
from plan import SOURCE
from play_control import inspect, OBSERVER
from report import BASE, DUPLICATE, INFRA, STAMP, TRACE, collect_errors, data, expected, lines, observed_packages, read_side, records, resolve, save, scrub
from runtime_evidence import Runtime


SIDES = ("Owner", "Friend")
LAB = ("rimsphere.multiplayer", "rimsphere.localprobe")
EXAMPLE = "rimsphere.example.buildingsetting"
PATCH_NOTE = re.compile(r"^\s*(?:\d\d:\d\d:\d\d(?:\.\d+)?\s+)?-\s*(PREFIX|POSTFIX|TRANSPILER|FINALIZER)\b")
ORDERS = {
    "Owner": ["ADMIN_MENU_READBACK " + speed for speed in ("normal", "keep", "pause")] +
             ["ADMIN_MENU_EXTERNAL_REFRESH", "ADMIN_MENU_RESTORED"],
    "Friend": ["ADMIN_MENU_GUEST_CLOCK " + speed for speed in ("normal", "keep", "pause")] +
              ["ADMIN_MENU_GUEST_DENIED", "ADMIN_MENU_GUEST_UNCHANGED", "ITEM_INITIAL", "WILD_PLANTS",
               "ITEM_BIDIRECTIONAL", "MELEE_PROJECTED", "GROUP_MOVING", "UNDRAFT_CLEARED"],
}


def token(value):
    # Never export arbitrary error messages, command lines, file system paths or account names.
    text = str(value or "")
    if re.fullmatch(r"[\w.-]{1,160}", text) and scrub(text) == text:
        return text
    return "" if not text else "隐藏"


def public_name(value):
    text = scrub(" ".join(value.split()))
    if re.search(r"(?i)(?:[a-z]:[\\/]|\\\\|<home>|<redacted>|\b\d{17}\b|[\w.+-]+@[\w.-]+\.)", text):
        return "隐藏"
    return text[:180]


def run_id(path):
    found = re.match(r"Probe-\d{8}-\d{6}-\d{3}", path.name)
    return found.group() if found else "未标时"


def registered(indices):
    # A copied index must not inflate the number of executions.
    seen = {}
    for src in indices:
        for row in records(src):
            # A separate export directory may contain our Chinese controls.csv.
            if "启动" in row and "可用" in row:
                break
            if not row.get("Run") or not row.get("List"):
                raise ValueError("缺少 Run 或 List，请检查 " + token(src.parent.name))
            run, profile = [resolve(row[col], src.parent).resolve() for col in ("Run", "List")]
            if run in seen and seen[run] != (profile, row):
                raise ValueError("同一运行有冲突的登记记录 " + run_id(run))
            seen[run] = profile, row
    for run in sorted(seen, key=lambda p: (run_id(p), p.name)):
        yield run, *seen[run]


def active(folder):
    try:
        tree = ET.parse(folder/"Config/ModsConfig.xml")
    except (OSError, ET.ParseError):
        return []
    return [(x.text or "").strip().lower() for x in tree.findall("./activeMods/li")]


def order(request, control):
    packages = [p for p in request if not (control and p == EXAMPLE)]
    if not control:
        packages.extend(LAB)
    if "ferny.loadthemlast" in packages:
        for p in ("sk.noambient", "vr.missilegirl"):
            if p in packages:
                packages.remove(p)
                packages.append(p)
    return packages


def match_key(request, targets):
    return tuple((p, targets.get(p)) for p in request)


def scope(package, targets, inventory):
    """Only count a dependency as part of a single-target test if transitively required."""
    others = set(targets) - INFRA - {package}
    selectors = {inventory[key]["package"]:p for p,key in targets.items()}
    pending, required = [package], set()
    while pending:
        p = pending.pop()
        if p in required or p not in targets:
            continue
        required.add(p)
        pending.extend(selectors.get(dep, dep) for dep in inventory[targets[p]].get("deps", []))
    if not others <= required:
        return "组合"
    if any(inventory[targets[p]].get("missing") for p in required):
        return "单项缺前置"
    return "单项含前置" if others else "单项"


def error_kind(sig):
    if DUPLICATE == sig:
        return "工坊同包重名"
    if "did not load any content" in sig:
        return "未载入内容"
    if "Patch operation" in sig:
        return "补丁操作"
    if "cross-reference" in sig:
        return "定义引用"
    if "Textures" in sig or "texture" in sig.lower():
        return "纹理"
    if "XML error" in sig:
        return "XML"
    if "LAB_FAIL" in sig or "SINGLE FAIL" in sig:
        return "探针失败"
    if "Exception" in sig:
        return "运行异常"
    return "其它"


def scan(paths):
    entries = collections.defaultdict(lambda: collections.defaultdict(list))
    related, registry = set(), set()
    for label, path in paths:
        candidates = {}
        for n, hit, text in collect_errors(path, path.name == "localprobe.log"):
            sig = signature(text)
            entries[sig][label].append(n)
            if hit:
                candidates[n] = sig
            if re.search(r"\[RimSphere(?:/|\])", text):
                related.add(sig)
        if candidates:
            # Harmony appends registered patches after the call stack. A listed
            # prefix does not show the method was running at the throw site.
            current = None
            for n, line in enumerate(lines(path), 1):
                if n in candidates or STAMP.match(line) or path.name == "localprobe.log":
                    current = candidates.get(n)
                if current and TRACE.search(line):
                    (registry if PATCH_NOTE.match(line) else related).add(current)
    return entries, related, registry - related


def controls(indices, inventory):
    accepted, rows, known = {}, [], set()
    for run, profile, reg in registered(indices):
        req, targets, problems = expected(profile, run, inventory)
        config = active(run/"Owner")
        src = run/"Owner/output.log"
        log = "\n".join(lines(src))
        commands = [s for s in log.splitlines() if "Command line arguments:" in s]
        if not commands or any("-headless" in s.lower() or "-quitafterboot" not in s.lower() for s in commands):
            problems.append("非渲染启动或缺命令行")
        if "RimWorld 1.7." not in log or "Save data folder overridden to " not in log:
            problems.append("版本或隔离目录缺证")
        if "Successfully recovered from errors and loaded play data." in log:
            problems.append("曾自动恢复")
        if config != order(req, True) or set(LAB) & set(config) or not targets or not (run/"workshop.txt").is_file():
            problems.append("清单不符或缺证")
        if reg["ExitCode"] != "0" or reg["Verification"] != "0":
            problems.append("退出或核验异常")
        entries, related, registry = scan([("Control", src)])
        if related or registry:
            problems.append("对照日志含联机栈")
        if not problems:
            # Sorted oldest to newest. Only use the latest valid identical list.
            accepted[match_key(req, targets)] = run_id(run), entries
            known.update(entries)
        rows.append([run_id(run), token(profile.stem), len(targets), int(not problems), len(entries),
                     "；".join(dict.fromkeys(p.split(" ")[0] for p in problems))])
    return accepted, rows, known


def map_trials(indices, inventory, manual_stops=()):
    rows, per_id, matches = [], {}, []
    for run, profile, reg in registered(indices):
        rid, label = run_id(run), token(profile.stem)
        req, targets, issues = expected(profile, run, inventory)
        folder = run/"Owner"
        observer = reg["Observer"].lower() == "true"
        actual = active(folder)
        src = folder/"output.log"
        info = inspect(src, actual, observer)
        log = "\n".join(lines(src))
        expected_order = order(req + ([OBSERVER] if observer else []), True)
        if (not targets or not (run/"workshop.txt").is_file() or actual != expected_order
                or any(p.startswith("rimsphere.") for p in actual)
                or "RimWorld 1.7." not in log or "Save data folder overridden to " not in log
                or "Successfully recovered from errors and loaded play data." in log):
            issues.append("隔离或清单缺证")
        issues.extend(info["invalid"])
        entries, related, registry = scan([("Map", src)])
        if related or registry:
            issues.append("含联机栈")
        pair_id = ""
        if reg.get("Pair"):
            pair = Path(reg["Pair"])
            snapshot = [x.strip().lower() for x in lines(pair/"workshop.txt") if x.strip()]
            if snapshot == req and not issues:
                pair_id = run_id(pair)
                peer, traces, _ = scan([(s, pair/s/"output.log") for s in SIDES])
                for sig in sorted((set(entries) & set(peer)) - {DUPLICATE}):
                    matches.append([rid, label, pair_id, hashlib.sha256(sig.encode()).hexdigest()[:16],
                                    error_kind(sig), int(sig in traces), positions(entries[sig], "Map"),
                                    *(positions(peer[sig], s) for s in SIDES)])
        stages = info["stages"]
        ticks = stages[-1]["tick"] - stages[0]["tick"] if len(stages) >= 2 else 0
        stop = reg["Stop"]
        if issues:
            state = "无效对照"
        elif rid in manual_stops:
            # An operator note can only invalidate a run, never turn a failure into a pass.
            state = "异常后人工结束" if info["failures"] else "人工结束"
        elif stop == "timeout":
            state = "超时"
        elif stop == "process-exit" and reg["ExitCode"] != "0":
            # A test interrupted externally can have the same exit code.
            state = "异常后非零退出，退出原因未证" if info["failures"] else "非零退出，原因未证"
        elif info["failures"]:
            state = "建图异常"
        elif (info["mapAndTicks"] and reg["Status"] in ("PASS", "REVIEW")
              and reg["Verification"] == "0" and stop in ("process-exit", "sample-end")):
            state = "已推进，存在报错" if info["errors"] or reg["Status"] == "REVIEW" else "建图推进通过"
        else:
            state = "仅初始化或未推进"
        rows.append([rid, label, len(targets), token(reg["Status"]), token(stop), token(reg["ExitCode"]),
                     state, int(bool(info["initLine"])), min((x["colonists"] for x in stages), default=0),
                     ticks, len(set(entries) - {DUPLICATE}), ",".join(str(n) for n, _ in info["failures"]),
                     pair_id, "；".join(dict.fromkeys(i.split(" ")[0] for i in issues))])
        for k in targets.values():
            per_id[k] = (rid, label, state)
    return rows, per_id, matches


def side_check(folder, request, scenario, problems):
    table, passed, issues = read_side(folder)
    problems.extend(folder.name + " " + msg for msg in issues)
    packages = [row[0] for row in table]
    if not INFRA.issubset(packages) or packages != order(request, False) or packages != active(folder):
        problems.append(folder.name + " 加载顺序或配置不符")
    probe = "\n".join(lines(folder/"localprobe.log"))
    if not re.search(r"\bWORKSHOP_MANIFEST packs=" + str(len(table)) + r"\b", probe):
        problems.append(folder.name + " 清单数量缺证")
    if scenario == "Orders":
        missing = [m for m in ORDERS[folder.name] if m not in probe]
        if missing:
            problems.append(folder.name + " 缺 " + ",".join(missing))
        if folder.name == "Friend" and not re.search(r"GROUND_ITEMS count=\d+ missing=0 mismatches=0\b", probe):
            problems.append("物品核对缺证")
    if folder.name == "Friend" and not passed:
        problems.append("客机未通过")
    return table


def positions(hits, label):
    return ",".join(map(str, hits.get(label, [])))


def compare(run, profile, row, inventory, accepted, known, errors, observations, runtime, content, live):
    req, targets, issues = expected(profile, run, inventory)
    rid, label = run_id(run), token(profile.stem)
    scenario = token(row.get("Scenario"))
    checks = [i.split(" ")[0] for i in issues]
    if not targets or not (run/"workshop.txt").is_file():
        checks.append("缺请求副本或工坊目标")
    if row["Status"] not in ("PASS", "REVIEW"):
        checks.append("运行器未通过")
    tables = [side_check(run/s, req, scenario, checks) for s in SIDES]
    context = runtime.check(rid, label, scenario, run, tables, checks)
    if not tables[0] or tables[0] != tables[1]:
        checks.append("双端清单不一致或缺失")
    actual = [{x[0]: x[1:] for x in table} for table in tables]
    observed = observed_packages(inventory, targets, actual)
    for side in actual:
        if any(side.get(p, ("",))[0] != inventory[k]["workshopId"] for p, k in targets.items()):
            checks.append("请求工坊目录未全部载入")
    paths = [(side + "/" + log, run/side/log) for side in SIDES for log in ("output.log", "localprobe.log")]
    entries, related, registry = scan(paths)
    ctrl_id, ctrl = accepted.get(match_key(req, targets), ("", {}))
    relevant = set(entries) - {DUPLICATE}
    repeated = (relevant & set(ctrl)) - related
    unknown = relevant - repeated - related
    empty = set()
    for sig, hits in sorted(entries.items()):
        m = re.match(r"Mod (.+) did not load any content\.", sig)
        if m:
            empty.add(m[1])
        state = ("含项目栈，需排查" if sig in related else "扫描重名" if sig == DUPLICATE else
                 "同序无联机启动复现" if sig in repeated else "其他清单对照同签名" if sig in known else "缺匹配对照")
        digest = hashlib.sha256(sig.encode()).hexdigest()[:16]
        errors.append([rid, label, digest, error_kind(sig), state, int(sig in registry), ctrl_id, positions(ctrl.get(sig, {}), "Control"),
                       *(positions(hits, s) for s, path in paths)])
    host_state, host_errors = content.review.get(run, ("", 0))
    verdict = ("运行未过或缺证" if checks else "完成，涉及项目栈" if related else
               "完成，房主检查待查" if host_state and host_state != "检查记录完整" else
               "完成，错误待查" if unknown or (row["Status"] == "REVIEW" and not relevant) else
               "完成，第三方环境同签名" if repeated else "场景通过")
    live.inspect(run, rid, label, row, targets, context, verdict, checks)
    if checks:
        verdict = "运行未过或缺证"
    for key, p in sorted(observed.items()):
        item = inventory[key]
        selected = targets.get(p) == key
        a, b = [side.get(p, ("", "", "", "")) for side in actual]
        owner, friend = (v[0] == item["workshopId"] for v in (a, b))
        same = owner and friend and a == b
        kind = scope(p, targets, inventory) if selected else "非请求目录"
        state = ("非请求目录" if not selected else "清单未证实一致" if not same else
                 "引擎报告同名模组空载" if item["name"] in empty else verdict)
        observations[key].append((rid, label, kind, selected, owner, friend, same, state, a, b))
        runtime.observe(rid, label, key, p, scenario, same, state, a, context)
    return [rid, label, scenario, token(row.get("Network")), token(row["Status"]), verdict,
            len(targets), len(tables[0]), len(tables[1]), ctrl_id, len(relevant), len(repeated),
            len(unknown), len(related), len(registry), int(DUPLICATE in entries), "；".join(dict.fromkeys(checks)),
            token(row.get("SHA256")), host_state, host_errors if host_state else ""]


def generate(root, plan, out, workshop=None, extras=(), content_only=False):
    inventory = data(plan/"manifest.json")
    pairs = list(registered(root.glob("*/results.csv")))
    content = Content(inventory, token)
    supplemental = extra_runs(extras)
    for run, profile, row in pairs:
        explicit = supplemental.pop(run, None)
        if explicit and explicit != profile:
            raise ValueError("补充运行所选清单与双端登记不同")
        if explicit or content_enabled(run):
            content.analyze(run, profile, run_id(run), "双端登记-" + token(row["Status"]))
    for run, profile in supplemental.items():
        content.analyze(run, profile, run_id(run), "补充房主记录")
    out.mkdir(parents=True, exist_ok=True)
    host = content.export(out)
    (out/"content-summary.json").write_text(json.dumps(host, indent=2, ensure_ascii=False)+"\n", encoding="utf8")
    if content_only:
        return host
    runtime = Runtime(inventory, workshop, token)
    live = LiveSamples(inventory, token)
    sources = [p for p in root.glob("*/controls.csv") if p.parent.resolve() != out.resolve()]
    accepted, valid, known = controls(sources, inventory)
    manual_stops = {s.strip() for s in lines(root/"evidence/manual-stops.txt") if s.strip()}
    maps, map_results, map_errors = map_trials(root.glob("*/play-controls.csv"), inventory, manual_stops)
    observations = {k: [] for k in inventory}
    errors = []
    runs = [compare(run, profile, row, inventory, accepted, known, errors, observations, runtime, content, live)
            for run, profile, row in pairs]
    counts = collections.Counter()
    states = collections.Counter()
    mods, details = [], []
    for key, seen in observations.items():
        item = inventory[key]
        cases, complete, singles, individual_runs = [], [], [], []
        for rid, label, kind, selected, owner, friend, same, state, a, b in seen:
            details.append([rid, label, token(key), kind, int(selected), int(owner), int(friend), int(same), state,
                            *(token(x) for x in a), *(token(x) for x in b)])
            if selected:
                cases.append((rid, label, state))
                if kind.startswith("单项"):
                    individual_runs.append((rid, kind, state))
                if state.startswith(("场景通过", "完成，")):
                    complete.append((rid, label, state))
                    if kind in ("单项", "单项含前置"):
                        singles.append((rid, kind, state))
        flags = [sum(x[n] for x in seen) for n in range(3, 7)]
        for stat, value in zip(("requested", "owner", "friend", "paired", "completed", "individual", "individualAttempt"),
                               flags + [complete, singles, individual_runs]):
            counts[stat] += int(bool(value))
        latest = cases[-1] if cases else ("", "", "实载非请求目录" if seen else "仅静态")
        states[latest[-1]] += 1
        mods.append([token(key), token(item["package"]), public_name(item["name"]), "|".join(map(token, item["versions"])),
                     "|".join(map(token, item["missing"])), "|".join(map(token, item["duplicates"])),
                     *flags, *latest, *(complete[-1] if complete else ("",)*3),
                     *(individual_runs[-1] if individual_runs else ("",)*3), singles[-1][0] if singles else "",
                     *map_results.get(key, ("", "", ""))])
    save(out/"mods.csv", "工坊ID 包名 名称 声明版本 缺前置 同包目录 请求次数 房主实载 客机实载 双端一致 最近请求 最近清单 最近结果 最近完成 完成清单 完成结果 最近单项请求 单项范围 单项结果 最近单项完成 最近单机建图 建图清单 建图组结果", mods)
    save(out/"observations.csv", "运行 清单 工坊ID 场景范围 请求 房主 客机 指纹一致 结果 房主目录 房主Defs 房主程序集 房主指纹 客机目录 客机Defs 客机程序集 客机指纹", details)
    save(out/"runs.csv", "运行 清单 场景 网络 脚本 复核 请求数 房主含本体 客机含本体 匹配对照 错误签名 同序复现 待查 涉及项目栈 仅补丁登记 重名 失败或缺证 构建SHA256 房主检查 房主检查错误", runs)
    save(out/"errors.csv", "运行 清单 签名 类别 归因线索 仅补丁登记 匹配对照 对照行 房主引擎行 房主探针行 客机引擎行 客机探针行", errors)
    save(out/"controls.csv", "启动 清单 请求数 可用 错误签名数 排除依据", valid)
    save(out/"map-trials.csv", "建图 清单 请求数 原状态 结束方式 退出码 复核 初始化 最少殖民者 观察刻差 错误签名 失败行 配对场次 证据问题", maps)
    save(out/"map-signatures.csv", "建图 清单 配对场次 签名 类别 配对含项目栈 建图行 房主引擎行 客机引擎行", map_errors)
    samples = live.export(out)
    summary = dict(inventory=len(inventory), runs=len(runs), validControls=sum(r[3] for r in valid), live=samples,
                   latestStates=states, runStates=collections.Counter(r[5] for r in runs),
                   mapTrials=collections.Counter(r[6] for r in maps), runtime=runtime.export(out), content=host, **counts)
    (out/"summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False)+"\n", encoding="utf8")
    notes = ["# 工坊实测与对照记录", "",
             f"工坊清单共 {len(inventory)} 项，登记 {len(runs)} 场，{counts['requested']} 项有运行请求。"
             f"至少一次双端同场目录与指纹一致 {counts['paired']} 项，其中 {counts['completed']} 项随场景完成，"
             f"单项共尝试 {counts['individualAttempt']} 项，其中含必需前置且完成 {counts['individual']} 项。"
             "已完成数包含错误待查的场景，缺声明前置的单项只计尝试。", "",
             "|各目录最近一次请求|数量|", "|---|---:|",
             *(f"|{k}|{v}|" for k, v in states.items()), "",
             "## 定义、程序集和玩法", "",
             f"双端逐项核对了 {summary['runtime']['defsCompared']} 个工坊目录的定义索引，其中 "
             f"{summary['runtime']['nonemptyDefinitions']} 项有非空定义。"
             f"有 {summary['runtime']['assembliesLoaded']} 项在双端实载了程序集，"
             f"{summary['runtime']['modulesVerified']} 项可用当前磁盘模块标识与定义明细复算启动指纹。"
             f"取得模组专项断言的有 {summary['runtime']['targeted']} 项。", "",
             "定义明细是加载期的完整类型名和 defName，未覆盖字段值、后续动态注入、翻译及资源。"
             "程序集计数只证明已加载，启动异常和缺少依赖另查错误记录。"
             "当前模块复算仅读取 PE 元数据，条件目录、旧版日志或工坊后续更新可能导致无法复算。"
             "类型分组由定义类型推断。物品建筑等宽泛类别只提示可能涉及的玩法。"
             "场景完成不等于执行过其中每个模组的操作，只有匹配到模组专有断言的记录才标注专项。", "",
             "查看 [逐项目录](runtime.csv)、[按实载类型及玩法分组](runtime-types.csv)、[每场定义与运行计数](runtime-runs.csv)、"
             "[逐项逐场类型及程序集](runtime-pairs.csv)。[空名与重名](definition-notes.csv) 和"
             "[定义引用警告](reference-warnings.csv) 单列。不同包可有意覆盖同类同名定义。", "",
             "实载类型按每项历次双端匹配记录汇总。定义和程序集数均为零的项目可能只含补丁、翻译或资源，"
             "静态目录提示不计入内容激活。一个目录可涉及多个玩法分组，分组数量不可相加。", "",
             "## 双端地面实物与固定年龄角色", "",
             f"房主在 {samples['sampledPackages']} 个目录生成过地面实物，另有 {samples['onlySkippedPackages']} 个目录只有跳过记录。"
             f"两端字段一致的有 {samples['observedMatches']} 条，整场通过且样本证据完整的有 {samples['passedSamples']} 条，"
             f"按工坊目录和物品定义去重后为 {samples['passedPackages']} 个目录、{samples['uniquePassedDefinitions']} 种实物。", "",
             "每个目录最多放置三种物品，客机在真实镜像地图按房主编号查找。逐行复核包、目录、定义、编号、位置、"
             "数量、材料、品质、耐久、禁止状态及实体类。缺失、跳过、待查和失败批次均不算通过。"
             "查看 [逐场](live-ground-runs.csv)、[逐目录](live-ground-mods.csv)、"
             "[逐场目录](live-ground-packs.csv) 和 [逐件物品](live-ground-items.csv)。", "",
             f"固定年龄角色 zhuer 有 {samples['ageRuns'].get('PASS', 0)} 场验证通过。"
             "检查房主与客机的初始活体和局中加入编号，以及客机对应位置的尸体。三者须为生物年龄 37 岁。"
             "无标记时按未命中或未请求记录。[固定年龄实测](live-age.csv)", "",
             "## 房主端实体与协议回环", "",
             f"内容检查共登记 {host['runs']} 场，{host['completeRuns']} 场有完整汇总，涉及 {host['packages']} 个工坊目录。"
             f"其中 {host['roundtripPackages']} 项有协议回环记录，按目录、定义及检查项去重后共 {host['uniqueRoundtrips']} 次。"
             f"{host['createdPackages']} 项有实体构造证据。全部检查表累计 {host['observed']['ERROR']} 条错误，"
             f"涉及 {host['everErrorPackages']} 项。被跳过 {host['observed']['SKIP']} 次，"
             f"定义被覆盖 {host['observed']['SHADOWED']} 次、未解析 {host['observed']['UNRESOLVED']} 次。", "",
             f"房主引擎日志累计有 {host['engineErrors']} 条错误。结合检查调用栈与现场诊断，"
             f"检查期间记录到 {host['probeEngineErrors']} 条错误、{host['probeEngineWarnings']} 条警告，"
             f"其中 {host['unlocatedErrors']} 条错误、{host['unlocatedWarnings']} 条警告未能唯一确定定义。"
             f"{host['reviewRuns']} 场需要复核，已定位到目录的有 {host['everReviewPackages']} 项，"
             f"其中 {host['pendingReviewPackages']} 项仍缺相同检查的无报错复测。", "",
             "房主在真实地图中使用实载定义进行构造、本地序列化和反序列化。单端及失败组合的有效记录可以计入房主覆盖，"
             "不会据此新增双端通过或专有玩法结论。完整指包和全场计数核对通过，仍可能包含检查错误。"
             "统计保留批次拆分前的错误。建造地点被拒绝另列。未完成场次的明细与错误保留，覆盖数只用完整场次。", "",
             "回环次数只表示返回数据满足所查字段。游戏另报的检查期错误与警告仍标记为 REVIEW。"
             f"有 {host['diagnosticsRuns']} 场提供现场诊断表，{host['matchedDiagnostics']} 条与引擎日志合并，"
             f"{host['standaloneDiagnostics']} 条独立保留。表错误与日志可源自同一问题，各栏不可相加推算故障总数。"
             "仅定位到一批物品时，保留整批候选，不给每个物品定责。后续同项须在完整记录与引擎日志中重新检查同一个定义与步骤，"
             "同包无检查错误或警告，且同阶段没有未定位问题。未生成检查表的重试保留上次完整记录。", "",
             "查看 [各来源](content-sources.csv)、[房主各场](content-runs.csv)、[逐项目录](content-mods.csv)、"
             "[逐场明细](content-packs.csv)、[按检查项统计](content-checks.csv)、[检查错误](content-errors.csv)、"
             "[定义未解析](content-unresolved.csv)、[房主引擎报错](content-engine-errors.csv)、"
             "[定义与现场行号](content-engine-links.csv) 和 [复核及后续实测](content-reviews.csv)。"
             "引擎日志包含第三方启动异常，独立统计，未归因到同组其它项目。", "",
             "## 无联机建图对照", "",
             f"共 {len(maps)} 场。其中 " + "、".join(f"{k} {v} 场" for k, v in summary["mapTrials"].items()) + "。"
             if maps else "尚无建图对照。", "",
             "建图推进要求同一玩家地图上存在殖民者，且观察到至少 120 个游戏刻。"
             "非零退出包含人工中断的可能，无法据此认定游戏崩溃。人工结束记录取自本机 manual-stops.txt，仍保留原始退出码和异常行。"
             "单机对照不计入联机通过数。查看 [逐场对照](map-trials.csv) 和 [相同错误签名](map-signatures.csv)。", "",
             "按运行时间分别保留最近请求和上一次完成证据。旧版构建的通过记录仅代表当时的清单和场景。"
             "组合失败无法定位每个模组的责任，单项只表示工坊组合范围，包含游戏、DLC、Harmony、联机与探针。"
             "工坊载入和指纹相同无法证明每项玩法、贴图、翻译或全部字段都经过验证。", "",
             "Orders 复核两端管理设置、物品抽查、允许和禁止、野生植物、近战投射、编队移动与解除征召标记。"
             "其它场景按运行器断言与客机 LAB_PASS 核验。清单缺失、次序不符或目录不符时保留失败记录。", "",
             "第三方环境同签名表示相同请求顺序下去掉联机和探针也在渲染启动时出现相同归一错误。"
             "对照只有启动证据，无法保证两次工坊内容未更新或发生相同玩法。其它清单同签名只作为线索。"
             "项目错误日志或调用栈出现项目代码时保留排查项。仅见 Harmony 补丁登记时单列。"
             "扫描重名另计，空载按名称提示，单凭空载无法判定模组不兼容。", "",
             "查看 [逐项结果](mods.csv)、[各场复核](runs.csv)、[两端指纹](observations.csv)、"
             "[错误及日志行号](errors.csv)、[渲染对照](controls.csv)。原始日志、密钥和本机路径不写入报告。"]
    (out/"report.md").write_text("\n".join(notes)+"\n", encoding="utf8")
    return summary


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--root", type=Path, default=BASE)
    cli.add_argument("--plan", type=Path, help="包含 manifest.json 的目录，默认优先 plan/fresh")
    cli.add_argument("--workshop", type=Path, default=SOURCE, help="仅用于对照当前程序集的工坊目录")
    cli.add_argument("--content-run", type=Path, nargs=2, metavar=("RUN", "LIST"), action="append", default=[],
                     help="额外房主证据，指定运行目录或 Owner 子目录和对应清单文件，可重复传入")
    cli.add_argument("--content-only", action="store_true", help="只刷新 content-*，不改动双端汇总")
    cli.add_argument("--out", type=Path)
    args = cli.parse_args()
    default_plan = args.root/"plan"
    if (default_plan/"fresh/manifest.json").is_file():
        default_plan = default_plan/"fresh"
    print(json.dumps(generate(args.root, args.plan or default_plan, args.out or args.root/"evidence", args.workshop,
                              args.content_run, args.content_only),
                     indent=2, ensure_ascii=False))
