"""Validate WorkshopContentChecks on its own. Host-side serialization is not a network test."""
from collections import Counter, defaultdict, namedtuple
import csv
import hashlib
from pathlib import Path
import re

from control import signature
from report import DUPLICATE, STAMP, collect_errors, expected, lines, read_side, save, scrub


HEADER = "PackageId Folder Type DefName Check Result Evidence".split()
DIAGNOSTICS = "PackageId Folder DefNames Check Error".split()
DONE = re.compile(r"\bWORKSHOP_CONTENT packs=(\d+) exercised=(\d+) roundtrips=(\d+) errors=(\d+) ms=(\d+)\b")
END = re.compile(r"resolved=(\d+) roundtrips=(\d+) skipped=(\d+) errors=(\d+)")
COUNTERS = ("ROUNDTRIP", "CREATED", "ACCEPTED", "REJECTED", "RESOLVED", "SHADOWED", "UNRESOLVED", "SKIP", "ERROR")
COLUMNS = "回环 创建 地点可用 地点拒绝 仅查定义 被覆盖 未解析 跳过 错误"
Observation = namedtuple("Observation", "rid label status complete stats source faults warnings")
Diagnostic = namedtuple("Diagnostic", "number package names check message")
ACTUAL = {"CREATED", "ROUNDTRIP", "ACCEPTED", "REJECTED", "ERROR"}
OBJECT = re.compile(r"(?:\bparent\s*=\s*|\bVerb_CompVerbOwner_|\bCompEquippable_|\bdef(?:Name)?\s*[=:]\s*)([\w.-]+)")


def diagnostic_blocks(path):
    """Read complete call stacks. The compact signature alone can miss late probe frames."""
    errors = {n: (project, signature(text)) for n, project, text in collect_errors(path)}
    start = None
    for n, line in enumerate(lines(path), 1):
        mark = STAMP.match(line)
        if mark or n in errors:
            if start is not None:
                yield start, level, project, sig, header, active, stage
            start = None
            if n in errors or (mark and mark[1] == "WARN"):
                start, active, stage = n, False, ""
                header = scrub(line)
                level = "ERROR" if n in errors else "WARN"
                project, sig = errors.get(n, (False, signature(header)))
        if start is None:
            continue
        active |= "VerifyWorkshopContent" in line
        if "ScribeTransferPacker." in line or "g__Transfer|" in line:
            stage = ".gift"
        elif "CanPlaceBlueprintAt" in line:
            stage = "build.location"
        elif "g__GroundItem|" in line:
            stage = ".ground"
        elif "g__Recipe|" in line:
            stage = "recipe.bill"
    if start is not None:
        yield start, level, project, sig, header, active, stage


def locate(header, stage, definitions):
    """Only resolve evidence-backed names. Never attribute an unnamed error to its whole group."""
    hits = set()
    for identifier in OBJECT.findall(header):
        # Verse load IDs append the ThingID and optionally a verb slot.
        # Preserve embedded numbers and never guess between matching prefixes.
        roots = [identifier.rstrip(".")]
        if re.search(r"_\d+$", identifier):
            roots.append(identifier.rsplit("_", 1)[0])
        for root in roots:
            for end in range(len(root), 0, -1):
                for package, dtype, test, row in definitions.get(root[:end], ()):
                    if not stage or test.endswith(stage):
                        hits.add((package, dtype, root[:end], test, row))
                if not root[end-1].isdigit():
                    break
    return hits.pop() if len(hits) == 1 else ("", "", "", stage, "")


def diagnostics(path, opened, by_pack, notes):
    """Validate optional Verse.Log.Error events against this run's own loaded folders and Def names."""
    result = []
    if path.is_file():
        with path.open(encoding="utf-8-sig", errors="replace", newline="") as stream:
            reader = csv.reader(stream, delimiter="\t", quoting=csv.QUOTE_NONE)
            if next(reader, []) != DIAGNOSTICS:
                notes.append("诊断表头不符")
            for n, row in enumerate(reader, 2):
                if len(row) != len(DIAGNOSTICS):
                    notes.append("诊断行残缺")
                    continue
                p, folder, raw, check, text = row
                p, names = p.lower(), raw.split(",")
                if (not p or not folder or opened.get(p) != folder or not check or
                        (check != "gift" and len(names) != 1) or
                        any(not name or name not in by_pack[p] for name in names)):
                    notes.append("诊断对象缺证")
                    p, names = "", []
                result.append(Diagnostic(n, p, names, check, " ".join(scrub(text).split())))
    return result


def joined_events(path, events):
    # The game writes multiline messages as multiple log lines, the TSV flattens them.
    # Match once per occurrence, including repeated identical messages for different Defs.
    remaining = list(events)
    # Prefer calls with an explicit check frame over equal startup/cleanup messages.
    blocks = [x for x in diagnostic_blocks(path) if x[5] or x[1] == "ERROR"]
    for n, level, project, sig, header, active, stage in sorted(blocks, key=lambda x: not x[5]):
        event = None
        if level == "ERROR" and remaining:
            head = " ".join(STAMP.sub("", header).split())
            for i, candidate in enumerate(remaining):
                if head and (candidate.message == head or candidate.message.startswith(head + " ")):
                    event = remaining.pop(i)
                    break
        yield n, level, project, sig, header, active, stage, event
    for event in remaining:
        # A mod may suppress the native log. Keep the explicit event, without fabricating a stack.
        yield "", "ERROR", False, signature(event.message), event.message, False, "", event


def live_location(event, stage, definitions):
    """A transfer lot identifies the pack, not the individual item that produced an error."""
    p, names, test = event.package, event.names, event.check
    if not p:
        return "", "", "", test, ""
    selector = {"gift": ".gift", "item.make": ".make",
                "build.validate": "build.location", "terrain.validate": "build.location"}.get(test, test)
    allowed = {name: [r for r in definitions[name] if r[0] == p] for name in names}
    if len(names) > 1:
        match = locate(event.message, selector, allowed)
        return match if match[0] else (p, "", "", test, "")
    name = names[0]
    hits = [r for r in allowed[name] if r[2].endswith(selector)]
    if len(hits) == 1:
        _, dtype, test, row = hits[0]
        return p, dtype, name, test, row
    # Missing a check row is possible when a game callback logged an error before throwing.
    return p, "", name, stage or test, ""


def diagnosis(sig):
    for fragment, kind in (("same load ID", "重复引用"), ("same list of load IDs", "重复引用列表"),
                           ("Could not get load ID", "缺失引用"), ("unique load ID", "对象标识冲突"),
                           ("Replaced verb", "动作被替换"), ("Cannot draw radius ring", "半径绘制异常")):
        if fragment in sig:
            return kind
    return ""


def enabled(run):
    return (any((run/name).is_file() for name in ("request-content.flag", "check-workshop-content.flag"))
            or (run/"Owner/workshop-content.tsv").is_file() or (run/"Owner/workshop-content-diagnostics.tsv").is_file())


def counts(stats):
    return [stats[k] for k in COUNTERS]


def extra_runs(extras):
    result = {}
    for run, profile in extras:
        run, profile = Path(run).resolve(), Path(profile).resolve()
        if run.name.lower() == "owner":
            run = run.parent
        if not run.is_dir() or not profile.is_file():
            raise ValueError("补充记录需要有效的运行目录和清单文件")
        if run in result and profile != result[run]:
            raise ValueError("同一补充运行登记了不同清单")
        result[run] = profile
    return result


class Content:
    def __init__(self, inventory, token):
        self.inventory = inventory
        self.token = token
        self.sessions = []
        self.packs = []
        self.exceptions = []
        self.unresolved = []
        self.history = defaultdict(list)
        self.checks = defaultdict(Counter)
        self.checked = defaultdict(set)
        self.trips = set()
        self.constructions = set()
        self.verified = set()
        self.counts = Counter()
        self.complete_counts = Counter()
        self.review = {}
        self.startup = Counter()
        self.engine = []
        self.links = []
        self.last_clean = {}
        self.faults = defaultdict(list)
        self.sources = defaultdict(Counter)
        self.source_items = defaultdict(lambda: defaultdict(set))
        self.indexed = Counter()
        self.diagnostic_totals = Counter()

    def engine_review(self, folder, rid, label, targets, definitions, events):
        groups, faults, warns = defaultdict(list), Counter(), Counter()
        stages, unmatched = set(), Counter()
        for n, level, project, sig, header, active, stage, event in joined_events(folder/"output.log", events):
            if sig == DUPLICATE or (not active and level == "WARN"):
                continue
            error = re.search(r"([\w.]+Exception)\b", sig)
            kind = diagnosis(sig) or (self.token(error[1]) if error else "引擎错误")
            digest = hashlib.sha256(sig.encode()).hexdigest()[:16]
            if level == "ERROR" and n:
                groups[(digest, kind, int(project), int(active))].append(n)
            if not (active or event):
                continue
            if event:
                p, dtype, name, test, row = live_location(event, stage, definitions)
                self.diagnostic_totals["matched" if n else "standalone"] += 1
            else:
                p, dtype, name, test, row = locate(header, stage, definitions)
            key = targets.get(p, "")
            (faults if level == "ERROR" else warns)[p] += 1
            if not name:
                unmatched[level] += 1
            if not key:
                stages.add(stage)
            # Keep the row and stack labels, never export arbitrary stack or game text.
            self.links.append([rid, label, n, level, digest, kind, int(project), self.token(key),
                               self.token(p), self.token(dtype), self.token(name), self.token(test),
                               row, "REVIEW" if name else "REVIEW-仅批次" if key else "REVIEW-未定位",
                               event.number if event else "", int(active),
                               ",".join(self.token(x) for x in event.names) if event else ""])
            self.faults[(key, dtype, name, test)].append((rid, label, level))
        for tag, refs in groups.items():
            self.engine.append([rid, label, *tag[:3], len(refs), ",".join(map(str, refs[:40])), tag[3]])
        return sum(map(len, groups.values())), faults, warns, stages, unmatched

    def analyze(self, run, profile, rid, runner):
        folder = run/"Owner"
        src = folder/"workshop-content.tsv"
        req, targets, notes = expected(profile, run, self.inventory)
        requested = {p for p in req if not p.startswith(("ludeon.", "rimsphere."))}
        if set(targets) != requested or not requested or not (run/"workshop.txt").is_file():
            notes.append("请求清单缺证")
        table, _, manifest_issues = read_side(folder)
        actual = {p: (key, int(asm)) for p, key, _, asm, _ in table}
        startup = {p for p, k in targets.items() if actual.get(p, ("",))[0] == self.inventory[k]["workshopId"]}
        self.startup.update(targets[p] for p in startup)
        if not table or len(table) != len(actual) or any(s.startswith("TSV") for s in manifest_issues):
            notes.append("启动清单缺证")
        log = "\n".join(lines(folder/"localprobe.log"))
        final = DONE.findall(log)
        label = self.token(profile.stem)
        definitions = defaultdict(list)
        by_pack = defaultdict(set)
        if not src.is_file():
            notes.append("未生成检查表")
        stats, opened, closed = defaultdict(Counter), {}, {}
        issues, tests, entries = defaultdict(set), defaultdict(set), Counter()
        resolved_defs = defaultdict(set)
        bad_rows = 0
        if src.is_file():
            with src.open(encoding="utf-8-sig", newline="", errors="replace") as stream:
                reader = csv.reader(stream, delimiter="\t", quoting=csv.QUOTE_NONE)
                if next(reader, []) != HEADER:
                    notes.append("内容表头不符")
                for n, row in enumerate(reader, 2):
                    if len(row) != len(HEADER):
                        bad_rows += 1
                        continue
                    package, key, dtype, name, test, result, note = row
                    package = package.lower()
                    item = targets.get(package)
                    if not item:
                        notes.append("非请求包")
                    if result == "ERROR":
                        first = re.match(r"^([\w.]+Exception)\b", note)
                        self.faults[(item or "", dtype, name, test)].append((rid, label, "TSV"))
                        self.exceptions.append([rid, label, n, self.token(item), self.token(package),
                            self.token(dtype), self.token(name), self.token(test),
                            self.token(first[1]) if first else "断言或载入失败",
                            hashlib.sha256(note.encode()).hexdigest()[:16]])
                    elif result == "UNRESOLVED":
                        self.unresolved.append([rid, label, n, self.token(item), self.token(package),
                                                self.token(dtype), self.token(name)])
                    if test == "package" and result == "ERROR" and not key:
                        issues[package].add("未激活")
                    elif item and key != self.inventory[item]["workshopId"]:
                        issues[package].add("实际工坊目录不符")
                    if test == "package" and result == "LOADED":
                        asm = re.fullmatch(r"assemblies=(\d+)", note)
                        if package in opened or not asm or actual.get(package) != (key, int(asm[1])):
                            issues[package].add("启动与入图清单不符")
                        opened[package] = key
                        continue
                    if test == "package.summary":
                        summary = END.fullmatch(note)
                        if not summary or package not in opened or package in closed:
                            issues[package].add("包汇总缺证或重复")
                            continue
                        resolved, tested, skipped, failed = map(int, summary.groups())
                        expected_status = "REVIEW" if failed else "EXERCISED" if tested else "NO_ROUNDTRIP"
                        if (result != expected_status or tested != stats[package]["ROUNDTRIP"] or
                                skipped != stats[package]["SKIP"] or failed != stats[package]["ERROR"]):
                            issues[package].add("包汇总计数不符")
                        if resolved != len(resolved_defs[package]):
                            issues[package].add("解析定义数量与明细不符")
                        closed[package] = resolved
                        continue
                    if result not in COUNTERS or not test:
                        issues[package].add("未知检查行")
                        continue
                    if (package not in opened and test != "package") or package in closed:
                        issues[package].add("包检查顺序不符")
                    stats[package][result] += 1
                    entries[result] += 1
                    if name and item and key == self.inventory[item]["workshopId"]:
                        by_pack[package].add(name)
                        # Unlike def.lookup, the deity probe explicitly asserts both
                        # translated and untranslated rules. It remains a RESOLVED
                        # count, never a construction or wire roundtrip.
                        deity_checked = (dtype == "MemeDef" and test == "ideology.deity" and
                                         result == "RESOLVED" and note == "memeConcept available in both rule sets")
                        if result in ACTUAL or deity_checked:
                            definitions[name].append((package, dtype, test, n))
                    if dtype and result not in ("SHADOWED", "UNRESOLVED") and not (
                            test == "def.lookup" and result == "ERROR"):
                        resolved_defs[package].add((dtype, name))
                    test_label = self.token(test)
                    self.checks[test_label][result] += 1
                    if item and result in ("ROUNDTRIP", "CREATED"):
                        tests[package].add((dtype, name, test_label, result))
        if bad_rows:
            notes.append("表内残缺行")
        if set(opened) != set(closed) or set(opened) != requested:
            notes.append("包未全部完成")
        if any(issues.values()):
            notes.append("包证据异常")
        measured = (len(opened), sum(s["ROUNDTRIP"] > 0 for s in stats.values()),
                    entries["ROUNDTRIP"], entries["ERROR"])
        if len(final) != 1 or tuple(map(int, final[0][:4])) != measured:
            notes.append("全场汇总缺证或计数不符")
        sidecar = folder/"workshop-content-diagnostics.tsv"
        events = diagnostics(sidecar, opened, by_pack, notes)
        if sidecar.is_file():
            self.diagnostic_totals["runs"] += 1
        engine_errors, faults, warns, unresolved, unmatched = self.engine_review(folder, rid, label, targets, definitions, events)
        missing_log = "缺少引擎日志" in manifest_issues
        active_errors, active_warns = sum(faults.values()), sum(warns.values())
        review = bool(active_errors or active_warns or entries["ERROR"])
        scope = "REVIEW" if review else "缺证" if notes or missing_log else "已检查"
        self.indexed[scope] += 1
        source = self.sources[runner]
        source.update(dict(runs=1, complete=int(not notes), review=int(review), startup=len(startup),
                           errors=entries["ERROR"], engine=active_errors, warnings=active_warns))
        items = self.source_items[runner]
        items["启动"].update(targets[p] for p in startup)
        if not notes:
            self.complete_counts.update(entries)
            source.update(entries)
            items["汇总"].update(targets.values())
            items["回环"].update(k for p, k in targets.items() if stats[p]["ROUNDTRIP"])
            items["构造"].update(k for p, k in targets.items() if stats[p]["CREATED"])
            if not missing_log:
                for name, rows in definitions.items():
                    for p, dtype, test, row in rows:
                        if not (faults[p] or warns[p] or stats[p]["ERROR"] or any(test.endswith(s) for s in unresolved)):
                            k = (targets[p], dtype, name, test)
                            self.last_clean[k] = max(self.last_clean.get(k, ""), rid)
        self.counts.update(entries)
        conclusion = ("未生成检查表" if not src.is_file() else "记录不全或冲突" if notes else
                      "REVIEW" if review else "缺引擎日志" if missing_log else "检查记录完整")
        self.review[run] = (conclusion, entries["ERROR"] + active_errors)
        self.sessions.append([rid, label, runner, conclusion, len(targets), len(startup), len(opened), len(closed), measured[1],
                              *counts(entries), engine_errors, int(final[0][4]) if len(final) == 1 else "",
                              bad_rows, "；".join(dict.fromkeys(i.split(" ")[0] for i in notes)),
                              int(not notes), int(not missing_log), scope, active_errors, active_warns,
                              unmatched["ERROR"], unmatched["WARN"], len(events) if sidecar.is_file() else ""])
        for p, item in targets.items():
            s = stats[p]
            status = ("REVIEW" if faults[p] or warns[p] or s["ERROR"] else
                      "包记录异常" if issues[p] else "无包汇总" if p not in closed else
                      "全场缺证" if notes else "缺引擎日志" if missing_log else "含未解析定义" if s["UNRESOLVED"] else
                      "有协议回环" if s["ROUNDTRIP"] else "有构造检查" if s["CREATED"] else "无实体回环")
            if not notes:
                self.verified.add(item)
                for dtype, name, test, result in tests[p]:
                    self.checked[test].add(item)
                    if result == "ROUNDTRIP":
                        self.trips.add((item, dtype, name, test))
                    else:
                        self.constructions.add((item, dtype, name))
            self.history[item].append(Observation(rid, label, status, not notes, s, runner, faults[p], warns[p]))
            self.packs.append([rid, label, self.token(item), self.token(p), int(p in startup), self.token(opened.get(p)),
                               status, closed.get(p, ""), *counts(s), "；".join(sorted(issues[p])),
                               runner, int(not notes), scope, faults[p], warns[p]])

    def export(self, out):
        rows = []
        trips = Counter(x[0] for x in self.trips)
        builds = Counter(x[0] for x in self.constructions)
        latest_errors = prior_errors = 0
        reviews, pending, linked = [], set(), set()
        for entry, events in sorted(self.faults.items()):
            key, dtype, name, test = entry
            if key:
                linked.add(key)
            rid, label, _ = max(events)
            followup = self.last_clean.get(entry, "")
            if not key or rid >= followup:
                followup = ""
                if key:
                    pending.add(key)
            counts_by_type = Counter(e[2] for e in events)
            reviews.append([self.token(key), self.token(dtype), self.token(name), self.token(test), rid, label,
                            counts_by_type["TSV"], counts_by_type["ERROR"], counts_by_type["WARN"], followup,
                            "后续同项未再报错" if followup else "REVIEW" if key else "REVIEW-未定位"])
        for key, item in self.inventory.items():
            history = sorted(self.history[key], key=lambda x: x.rid)
            previous = sum(x.stats["ERROR"] for x in history)
            default = Observation("", "", "未登记", False, Counter(), "", 0, 0)
            latest = history[-1] if history else default
            full = [x for x in history if x.complete]
            last_full = full[-1] if full else default
            latest_errors += int(latest.stats["ERROR"] > 0)
            prior_errors += int(previous > 0)
            rows.append([self.token(key), self.token(item["package"]), len(history), self.startup[key],
                         len(full), trips[key], builds[key], previous, *latest[:3], *counts(latest.stats),
                         latest.source, last_full.rid, last_full.label, last_full.source, last_full.status,
                         sum(x.faults for x in history), sum(x.warnings for x in history),
                         "REVIEW" if key in pending else "后续同项未再报错" if key in linked else ""])
        source_rows = []
        for name, s in sorted(self.sources.items()):
            items = self.source_items[name]
            source_rows.append([name, s["runs"], s["complete"], s["review"],
                                *(len(items[k]) for k in ("启动", "汇总", "回环", "构造")),
                                s["ROUNDTRIP"], s["CREATED"], s["errors"], s["engine"], s["warnings"]])
        save(out/"content-sources.csv", "来源 场次 完整汇总场次 有问题场次 启动目录 完整目录 回环目录 构造目录 "
             "完整场次回环 完整场次构造 所有表错误 检查期错误 检查期警告", source_rows)
        save(out/"content-runs.csv", "运行 清单 来源 复核 请求数 启动目录吻合 入图检查数 有汇总 有回环包数 "+COLUMNS+
             " 引擎错误另计 耗时毫秒 残缺行 证据问题 完整汇总 有引擎日志 内容复核 检查期错误 检查期警告 未定位错误 未定位警告 诊断表行数", sorted(self.sessions))
        save(out/"content-packs.csv", "运行 清单 工坊ID 包名 启动目录吻合 入图检查目录 复核 可解析定义 "+COLUMNS+
             " 证据问题 来源 完整汇总 整场内容复核 检查期错误 检查期警告", sorted(self.packs))
        save(out/"content-errors.csv", "运行 清单 内容表行 工坊ID 包名 定义类型 定义名 检查项 原因类别 现场摘要指纹", sorted(self.exceptions))
        save(out/"content-unresolved.csv", "运行 清单 内容表行 工坊ID 包名 定义类型 定义名", sorted(self.unresolved))
        save(out/"content-engine-errors.csv", "运行 清单 签名 原因类别 日志含项目名 次数 前40行号 检查栈", sorted(self.engine))
        save(out/"content-engine-links.csv", "运行 清单 房主引擎行 级别 签名 原因类别 日志含项目名 工坊ID 包名 定义类型 定义名 检查项 内容表行 复核 诊断表行 检查栈 诊断候选定义",
             sorted(self.links, key=lambda r: (r[0], r[2] or float("inf"), r[14] or 0)))
        save(out/"content-reviews.csv", "工坊ID 定义类型 定义名 检查项 最近异常运行 最近异常清单 表错误 检查期错误 检查期警告 后续同项运行 复核", reviews)
        save(out/"content-checks.csv", "检查项 完整场次涉及构造或回环包数 "+COLUMNS,
             ([name, len(self.checked[name]), *counts(s)] for name, s in sorted(self.checks.items())))
        save(out/"content-mods.csv", "工坊ID 包名 登记次数 启动实载次数 完整次数 去重回环 去重构造 累计错误 最近运行 最近清单 最近结果 "+COLUMNS+
             " 最近来源 最近完整运行 最近完整清单 最近完整来源 最近完整结果 累计检查期错误 累计检查期警告 异常跟踪", rows)
        return dict(runs=len(self.sessions), completeRuns=sum(s["complete"] for s in self.sources.values()),
                    startupPackages=len(self.startup), engineErrors=sum(x[5] for x in self.engine),
                    probeEngineErrors=sum(x[3] == "ERROR" for x in self.links),
                    probeEngineWarnings=sum(x[3] == "WARN" for x in self.links),
                    unlocatedErrors=sum(x[3] == "ERROR" and not x[10] for x in self.links),
                    unlocatedWarnings=sum(x[3] == "WARN" and not x[10] for x in self.links),
                    diagnosticsRuns=self.diagnostic_totals["runs"], matchedDiagnostics=self.diagnostic_totals["matched"],
                    standaloneDiagnostics=self.diagnostic_totals["standalone"],
                    reviewRuns=self.indexed["REVIEW"], everReviewPackages=len(linked), pendingReviewPackages=len(pending),
                    sources={r[0]: dict(runs=r[1], completeRuns=r[2], reviewRuns=r[3], roundtripPackages=r[6]) for r in source_rows},
                    packages=len(self.verified), roundtripPackages=len(trips), createdPackages=len(builds),
                    uniqueRoundtrips=len(self.trips), uniqueCreated=len(self.constructions),
                    everErrorPackages=prior_errors, lastErrorPackages=latest_errors,
                    observed={k: self.counts[k] for k in COUNTERS},
                    complete={k: self.complete_counts[k] for k in COUNTERS})
