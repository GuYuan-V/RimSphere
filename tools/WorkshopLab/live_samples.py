"""Independent validation of the live, two-map workshop fixtures, by execution and workshop folder."""
from collections import Counter, defaultdict
import csv
from itertools import zip_longest
import re

from report import lines, save


GROUND = "PackageId Folder DefName HostId X Z Count Stuff Quality HitPoints Forbidden RuntimeType Result Evidence".split()
HOST = re.compile(r"\bWORKSHOP_GROUND_HOST sampledPacks=(\d+) samples=(\d+) skips=(\d+) errors=(\d+)\s*$", re.M)
GUEST = re.compile(r"\bWORKSHOP_GROUND_GUEST expected=(\d+) matched=(\d+) errors=(\d+)\s*$", re.M)
PUPA = "pupa.insectgirls"
SENT = re.compile(r"\bFIXED_KIND_SENT (fixed-start|fixed-join) zhuer ([1-9]\d*)\s*$", re.M)
OK = re.compile(r"\bFIXED_KIND_OK (fixed-start|fixed-join) zhuer id=([1-9]\d*) age=37 corpse=(True|False)\s*$", re.M)
KINDS = {"apparel", "weapon", "material", "medicine", "food", "stack", "item"}


def marker(run, name):
    values = list(lines(run/("orders-" + name)))
    return values[0] if len(values) == 1 else ""


def read_ground(path, issues):
    rows = []
    if not path.is_file():
        issues.add("缺少实物表")
        return rows
    with path.open(encoding="utf-8-sig", errors="replace", newline="") as stream:
        reader = csv.reader(stream, delimiter="\t", quoting=csv.QUOTE_NONE)
        if next(reader, None) != GROUND:
            issues.add("实物表头不符")
        for row in reader:
            if len(row) != len(GROUND) or any("\ufffd" in s for s in row):
                issues.add("实物行残缺")
                row = None
            rows.append(row)
    return rows


def definitions_agree(context, package, name, age=False):
    left, right, bad = context[:3]
    if left is None or right is None or package in bad:
        return False
    # Custom ThingDefs can use their own runtime subclass name.
    def present(table):
        return any((d == "Verse.PawnKindDef/zhuer" if age else d.partition("/")[2] == name)
                   for d in table.get(package, ()))
    return present(left) and present(right)


def check_age(run, logs, targets, context, active):
    owner, friend = logs
    ids = [marker(run, s) for s in ("fixed-start", "fixed-join")]
    position = marker(run, "fixed-body")
    sent, ok = SENT.findall(owner), OK.findall(friend)
    triggered = any("FIXED_KIND_" in log for log in logs) or any(
        (run/("orders-fixed-"+s)).is_file() for s in ("start", "join", "body"))
    checks = []
    problems = set()
    for i, stage in enumerate(("fixed-start", "fixed-join")):
        valid = bool(re.fullmatch("[1-9]\\d*", ids[i]))
        checks.extend([int(valid and sent.count((stage, ids[i])) == 1),
                       int(valid and ok.count((stage, ids[i], "False" if i else "True")) == 1)])
    body = int(bool(re.fullmatch(r"\d+,\d+", position)) and checks[1])
    if triggered:
        if not active or PUPA not in targets or not definitions_agree(context, PUPA, "zhuer", True):
            problems.add("固定年龄包或双端角色定义不符")
        if (not all(checks) or not body or ids[0] == ids[1] or len(sent) != 2 or len(ok) != 2 or
                owner.count("FIXED_KIND_") != 2 or
                len(re.findall(r"FIXED_KIND_(?!STATUS )", friend)) != 2 or
                [s[0] for s in sent] != ["fixed-start", "fixed-join"] or
                [s[0] for s in ok] != ["fixed-start", "fixed-join"]):
            problems.add("固定年龄活体、尸体或中途加入证据不符")
    return triggered, checks + [body], problems


def skip_reason(note):
    if note == "no item definitions in package":
        return "无物品定义"
    if note == "no safe empty cell remaining":
        return "无安全空格"
    if note == "no available default material":
        return "无默认材料"
    return "定义筛选跳过"


def check_ground(run, logs, targets, context, folders):
    issues, ids, cells, defs = set(), set(), set(), set()
    totals, packages, items = Counter(), defaultdict(Counter), []
    host, guest = [read_ground(run/s/"workshop-ground.tsv", issues) for s in ("Owner", "Friend")]
    for n, (a, b) in enumerate(zip_longest(host, guest), 2):
        if not a:
            issues.add("房主行缺失或客机多出行")
            continue
        p, folder, name, ident, x, z, count, stuff, quality, hp, forbidden, kind, action, note = a
        key = targets.get(p)
        stats = packages[p]
        stats["rows"] += 1
        valid = key and folders[p] == folder
        if not valid:
            issues.add("实物包或目录不符")
            stats["errors"] += 1
        if action != "SPAWNED":
            if action == "SKIP":
                stats["skips"] += 1
                totals["skips"] += 1
                reason = skip_reason(note)
                stats[reason] += 1
                if any(a[3:12]):
                    issues.add("跳过行含实物字段")
            else:
                reason = "房主实物报错"
                issues.add(reason)
                stats["errors"] += 1
                totals["errors"] += 1
            if b != a:
                issues.add("跳过或错误行不同")
                stats["errors"] += 1
            items.append((n, key, p, a, reason, ""))
            continue
        stats["samples"] += 1
        totals["samples"] += 1
        mismatch = []
        if (not name or not kind or note not in KINDS or not re.fullmatch(r"[1-9]\d*", ident)
                or not x.isdecimal() or not z.isdecimal() or count not in ("1", "2", "3")
                or (hp and not hp.isdecimal()) or forbidden not in ("", "True", "False")):
            mismatch.append("实物字段无效")
        if ident in ids or (x,z) in cells or (p,name) in defs or stats["samples"] > 3:
            mismatch.append("重复ID、坐标、定义或超过取样上限")
        ids.add(ident)
        cells.add((x,z))
        defs.add((p,name))
        if not definitions_agree(context, p, name):
            mismatch.append("双端缺定义证据")
        if not b:
            mismatch.append("客机行缺失")
        else:
            mismatch.extend(field for field,i,j in zip(GROUND[:12],a,b) if i != j)
            if b[12] != "MATCH":
                mismatch.append(b[13] if b[13] in ("missing remote id", "duplicate remote id") else "客机未匹配")
            elif note != b[13]:
                mismatch.append("物品种类不符")
        if mismatch or not valid:
            issues.add("实物未匹配")
            stats["errors"] += 1
            result = "不符"
        else:
            stats["matches"] += 1
            totals["matches"] += 1
            result = "字段一致"
        items.append((n, key, p, a, result, "|".join(mismatch)))
    if set(packages) != set(targets):
        issues.add("实物表未覆盖请求包")
    totals["sampledPacks"] = sum(bool(s["samples"]) for s in packages.values())
    expected = str(totals["samples"])
    if (marker(run, "workshop-ground") != expected or "WORKSHOP_GROUND_DIFF" in logs[1] or
            HOST.findall(logs[0]) != [tuple(str(totals[k]) for k in ("sampledPacks","samples","skips","errors"))] or
            GUEST.findall(logs[1]) != [(expected,str(totals["matches"]),"0")]):
        issues.add("实物标记或汇总不符")
    return issues, totals, packages, items


class LiveSamples:
    def __init__(self, inventory, token):
        self.inventory, self.token = inventory, token
        self.ground, self.ages, self.items, self.packs = [], [], [], []
        self.history = defaultdict(list)
        self.counts, self.age_counts, self.by_kind = Counter(), Counter(), Counter()
        self.unique = set()

    def inspect(self, run, rid, label, row, targets, context, verdict, checks):
        logs = ["\n".join(lines(run/s/"localprobe.log")) for s in ("Owner", "Friend")]
        requested = (run/"request-content.flag").is_file()
        active = requested and row.get("Scenario") == "Orders" and (run/"check-orders.flag").is_file()
        ground = ((run/"orders-workshop-ground").is_file() or any((run/s/"workshop-ground.tsv").is_file()
                  for s in ("Owner","Friend")) or any("WORKSHOP_GROUND_" in log for log in logs))
        age, age_fields, problems = check_age(run, logs, targets, context, active)
        if not (ground or age or requested or PUPA in targets):
            return
        folders = {p:self.inventory[k]["workshopId"] for p,k in targets.items()}
        totals, packs, items = Counter(), defaultdict(Counter), []
        if ground:
            errors, totals, packs, items = check_ground(run, logs, targets, context, folders)
            problems.update(errors)
            if not active:
                problems.add("实物检查未按目标启动")
        if problems:
            checks.extend(sorted(problems))
        result = ("FAIL" if checks else "PASS" if verdict == "场景通过" and row["Status"] == "PASS" else "REVIEW")
        base = [rid, label, self.token(row["Status"]), self.token(row.get("SHA256"))]
        if age or PUPA in targets:
            age_state = result if age else "未命中" if requested else "未请求"
            self.age_counts[age_state] += 1
            self.ages.append([*base, self.token(targets.get(PUPA)), PUPA, age_state, *age_fields, "；".join(sorted(problems))])
            if age_state == "PASS":
                context[4][PUPA] = "zhuer 初始活体与尸体、局中加入，生物年龄37"
        if not (ground or requested):
            return
        state = "无实物记录" if not ground else "全跳过" if result == "PASS" and not totals["samples"] else result
        self.counts[state] += 1
        self.ground.append([*base, state, len(targets), totals["sampledPacks"], totals["samples"], totals["matches"],
                            totals["matches"] if state == "PASS" else 0, totals["skips"], totals["errors"], "；".join(sorted(problems))])
        for p, key in targets.items():
            s = packs[p]
            status = ("未命中" if not s["rows"] else "实物异常" if s["errors"] else "无物品定义" if
                      not s["samples"] and s["无物品定义"] else "已跳过" if not s["samples"] else state)
            passed = s["matches"] if status == "PASS" else 0
            self.packs.append([rid,label,self.token(key),self.token(p),state,status,s["samples"],s["matches"],passed,
                               s["skips"],s["errors"]])
            self.history[key].append((rid,label,status,s["samples"],s["matches"],passed,s["skips"]))
        for n,key,p,a,match,diff in items:
            passed = state == "PASS" and match == "字段一致"
            if passed:
                self.unique.add((key,a[2]))
                self.by_kind[a[13]] += 1
            self.items.append([rid,label,n,self.token(key),self.token(p),*(self.token(s) for s in a[1:12]),
                               a[13] if a[13] in KINDS else "",match,diff,state,int(passed)])

    def export(self, out):
        base = "运行 清单 运行器 构建SHA256 "
        save(out/"live-ground-runs.csv", base+"实物结果 请求目录 采样目录 房主实物 字段吻合 通过样本 跳过行 房主错误 证据问题", self.ground)
        save(out/"live-ground-packs.csv", "运行 清单 工坊ID 包名 整场实物结果 目录实物结果 房主实物 字段吻合 通过样本 跳过行 异常行", self.packs)
        save(out/"live-ground-items.csv", "运行 清单 证据行 工坊ID 包名 实载目录 定义名 房主ID X Z 数量 材料 品质 耐久 禁止 实体类 种类 匹配 差异 整场实物结果 通过", self.items)
        save(out/"live-age.csv", base+"工坊ID 包名 固定年龄结果 房主初始 客机初始37岁 房主局中 客机局中37岁 初始尸体37岁 证据问题", self.ages)
        rows, passed, matches, sampled, skipped = [], 0, 0, 0, 0
        for key,m in self.inventory.items():
            history = self.history[key]
            latest = history[-1] if history else ("","","未登记")
            success = [r for r in history if r[5]]
            totals = [sum(r[i] for r in history) for i in range(3,7)]
            passed += totals[2]
            matches += totals[1]
            sampled += int(bool(totals[0]))
            skipped += int(bool(totals[3]) and not totals[0])
            rows.append([self.token(key),self.token(m["package"]),len(history),*totals,*latest[:3],
                         *(success[-1][:2] if success else ("",""))])
        save(out/"live-ground-mods.csv", "工坊ID 包名 登记场次 房主实物 字段吻合 通过样本 跳过行 最近登记 最近清单 最近实物结果 最近通过 通过清单", rows)
        return dict(groundRuns=dict(self.counts),ageRuns=dict(self.age_counts),sampledPackages=sampled,
                    onlySkippedPackages=skipped, observedMatches=matches, passedSamples=passed,
                    passedPackages=len({k for k,_ in self.unique}), uniquePassedDefinitions=len(self.unique),
                    passedKinds=dict(self.by_kind))
