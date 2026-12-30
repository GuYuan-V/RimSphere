"""Read-only checks for RealCoopProbe's per-pack Def and assembly manifests."""
import collections
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
from xml.etree import ElementTree as ET

from plan import VERSION, version
from report import lines, save


FLAGS = {"ammo": "ferny.progressionammunition", "containers": "andromeda.packablecontainers",
         "smartCombat": "lordfelix.smartcombat"}
DOMAINS = {
    "物品或建筑": "ThingDef ThingCategoryDef StuffCategoryDef BuildableDef StorageGroupDef",
    "生产和工作": "RecipeDef WorkGiverDef WorkTypeDef JobDef",
    "人物及动物": "PawnKindDef BackstoryDef AlienBackstoryDef TraitDef LifeStageDef GeneDef RaceDef",
    "医疗": "HediffDef BodyPartDef BodyPartGroupDef BodyDef ChemicalDef",
    "战斗": "DamageDef AbilityDef ProjectileDef ManeuverDef",
    "交易与派系": "TraderKindDef FactionDef TradeCurrencyDef",
    "地图与地形": "GenStepDef BiomeDef TerrainDef TileMutatorDef WorldObjectDef",
    "界面与表格": "PawnColumnDef PawnTableDef MainButtonDef DesignationCategoryDef GameIconDef",
    "事件与任务": "QuestScriptDef IncidentDef StorytellerDef SitePartDef",
    "研究": "ResearchProjectDef ResearchTabDef ResearchProjectTagDef",
    "视觉及音效": "SoundDef FleckDef EffecterDef FaceAnimationDef HairDef",
    "关系与思想": "ThoughtDef PreceptDef MemeDef PawnRelationDef",
}
BY_TYPE = {name: domain for domain, names in DOMAINS.items() for name in names.split()}


def folder_options(root, item):
    xml = root/"LoadFolders.xml"
    if xml.is_file():
        tree = ET.parse(xml).getroot()
        best = max((node for node in tree if version(node.tag) and version(node.tag) <= VERSION),
                   key=lambda node: version(node.tag), default=None)
        if best is not None:
            return [((node.text or "").strip().strip("/\\") or ".", node.attrib) for node in best if node.text]
    return [(folder, {}) for folder in item.get("folders", [])]


def enabled(options, active):
    for condition, value in options.items():
        ids = {s.strip().lower() for s in value.split(",") if s.strip()}
        if condition.lower() == "ifmodactiveall" and not ids <= active:
            return False
        if condition.lower() == "ifmodactive" and not ids & active:
            return False
        if condition.lower() == "ifmodnotactive" and ids & active:
            return False
    return True


def resource_candidates(source, key, item):
    """Only static folder hints. An XML or language folder is not proof it was applied."""
    if source is None:
        return ""
    root = (source/key).resolve()
    if not root.is_relative_to(source) or not root.is_dir():
        return ""
    types = {"Languages": "翻译", "Textures": "贴图", "Sounds": "音效", "Patches": "XML补丁",
             "Assets.zip": "资源包", "Defs": "定义目录", "Assemblies": "程序集目录"}
    found = set()
    for name in item.get("folders", []):
        folder = (root/name).resolve()
        if folder.is_relative_to(root) and folder.is_dir():
            found.update(label for relative, label in types.items() if (folder/relative).exists())
    return "|".join(sorted(found)) or "未识别"


def modules(source, inventory):
    """Compare with the current Workshop tree as a second source, preserving historical results."""
    binary = shutil.which("pwsh")
    if source is None or not source.is_dir() or not binary:
        return {}
    source = source.resolve()
    candidates = collections.defaultdict(list)
    paths = {}
    for key, item in inventory.items():
        root = (source/key).resolve()
        if not root.is_relative_to(source) or not root.is_dir():
            continue
        try:
            for subdir, options in folder_options(root, item):
                folder = (root/subdir/"Assemblies").resolve()
                if not folder.is_relative_to(root) or not folder.is_dir():
                    continue
                for file in folder.rglob("*.dll"):
                    path = file.resolve()
                    if path.is_relative_to(root):
                        candidates[key].append((paths.setdefault(path, len(paths)), options))
        except (OSError, ET.ParseError):
            continue
    if not paths:
        return {}
    try:
        reader = Path(__file__).with_name("Read-ModuleIdentifiers.ps1")
        run = subprocess.run([binary, "-NoLogo", "-NonInteractive", "-File", str(reader)],
                             input=json.dumps(list(map(str, paths))), text=True, encoding="utf8",
                             capture_output=True, check=True, timeout=90)
    except (OSError, subprocess.SubprocessError):
        return {}
    ids = run.stdout.splitlines()
    if len(ids) != len(paths) or not all(re.fullmatch("[a-f0-9]{32}|-", x) for x in ids):
        return {}
    files = tuple(paths)
    return {k: [(index, files[index].name, ids[index], opts) for index, opts in entries]
            for k, entries in candidates.items()}


def fingerprint(defs, identifiers=()):
    # Mirrors Convert.ToHexString(SHA256.HashData(...)) in WorkshopChecks.cs.
    values = [*sorted(identifiers), *defs]
    return hashlib.sha256("\n".join(values).encode()).hexdigest().upper()


def def_table(folder, table):
    path = folder/"workshop-defs.tsv"
    if not path.is_file():
        return None, set()
    definitions = {row[0]: [] for row in table}
    bad = set()
    for line in lines(path):
        pkg, separator, value = line.partition("\t")
        pkg = pkg.lower()
        # An empty defName is a content warning even when both clients loaded
        # exactly the same malformed Def. Keep the row to verify its fingerprint.
        if not separator or pkg not in definitions or "\t" in value or not re.fullmatch(r"[^/]+/.*", value):
            bad.add(pkg if pkg in definitions else "")
            continue
        definitions[pkg].append(value)
    for pkg, _, count, dlls, digest in table:
        defs = definitions[pkg]
        # The probe uses StringComparer.Ordinal (UTF-16 code units).
        if len(defs) != int(count) or defs != sorted(defs, key=lambda s: s.encode("utf-16-be")):
            bad.add(pkg)
        if int(dlls) == 0 and fingerprint(defs) != digest.upper():
            bad.add(pkg)
    return definitions, bad


def live_evidence(run, tables, problems):
    """Check the later LIVE_MODS snapshot independently from startup manifests."""
    owner, guest = logs = ["\n".join(lines(run/side/"localprobe.log")) for side in ("Owner", "Friend")]
    seen = 0
    for text, table in zip(logs, tables):
        active = {x[0] for x in table}
        markers = re.findall(r"\bLIVE_MODS totalWithProbe=(\d+)([^\n]*)", text)
        if markers:
            seen += 1
        for total, flags in markers:
            if int(total) != len(table):
                problems.append("运行期实载数与清单不符")
            actual = dict(re.findall(r"(\w+)=(True|False)", flags))
            for k, p in FLAGS.items():
                if actual.get(k) != str(p in active):
                    problems.append("运行期启用标记不符 " + k)
    if seen == 1:
        problems.append("单端缺运行期实载标记")
    # The fixture is meaningful only when id, expected state and presence all agree.
    h = re.search(r"HOST_GRASS id=(-?\d+) expected=(True|False) yield=(\S+)", owner)
    g = re.search(r"GUEST_GRASS id=(-?\d+) expected=(True|False) present=(True|False)", guest)
    grass = "无草地明细"
    if h or g:
        if not h or not g or h.groups()[:2] != g.groups()[:2] or g[2] != g[3]:
            problems.append("草地投射与房主不符")
            grass = "未通过"
        else:
            grass = "非投射草被过滤" if h[2] == "False" else "可交互草同步"
    targeted = {}
    if "GUARD_APPLIED" in owner and all(flag in guest for flag in
            ["SMART_TRAYS", "SMART_GUARD_MOVED", "SMART_EQUIPPED", "SMART_STOWED"]):
        targeted[FLAGS["smartCombat"]] = "守卫、装备与收起"
    crate = re.search(r"CARGO_FIXTURE (\w+)", owner)
    if crate and "CARGO_PACKED " + crate[1] in guest and "CARGO_FORBID_ROUNDTRIP" in guest:
        targeted[crate[1]] = "打包物品及禁止往返"
    return seen, grass, targeted


def module_status(row, defs, options, active, providers):
    if row is None:
        return "无同场指纹", ""
    total = int(row[2])
    if not total:
        return ("条件或未激活" if options else "无程序集"), ""
    if defs is None and int(row[1]):
        return "缺定义明细", ""
    # A versioned load folder can override a root assembly of the same name.
    # Also account for common dependencies already bound by earlier packages.
    loaded = {name.lower(): (name, guid) for i, name, guid, opts in options if enabled(opts, active)}
    if len(loaded) != total or any(guid == "-" for name, guid in loaded.values()):
        return "当前候选数或元数据不符", ""
    current = {k: guid for k, (name, guid) in loaded.items()}
    if fingerprint(defs or [], current.values()) != row[3].upper():
        current = {k: providers.get(k, guid) for k, guid in current.items()}
    if fingerprint(defs or [], current.values()) != row[3].upper():
        return "当前模块与记录指纹不符", ""
    for name, guid in current.items():
        providers.setdefault(name, guid)
    return "模块与定义复算相符", "|".join(sorted(name for name, guid in loaded.values()))


class Runtime:
    def __init__(self, inventory, source, token):
        self.inventory = inventory
        self.source = source.resolve() if source and source.is_dir() else None
        self.modules = modules(source, inventory)
        self.rows = []
        self.runs = []
        self.anomalies = []
        self.references = []
        self.per_item = collections.defaultdict(list)
        self.token = token

    def check(self, rid, label, scenario, run, tables, problems):
        (left, bad_a), (right, bad_b) = (def_table(run/s, t) for s, t in zip(("Owner", "Friend"), tables))
        covered = left is not None and right is not None
        different = set()
        if bad_a or bad_b:
            problems.append("定义明细格式、计数、顺序或摘要不符")
        if covered:
            different = {p for p in set(left) | set(right) if left.get(p) != right.get(p)}
            if different:
                problems.append("双端定义明细不同")
        elif left is not None or right is not None:
            problems.append("仅单端有定义明细")
        seen, grass, targeted = live_evidence(run, tables, problems)
        active = {r[0] for r in tables[0]}
        state = ("有差异" if different or bad_a or bad_b else "双端逐项一致" if covered and active else
                 "仅单端" if left is not None or right is not None else "未取得明细")
        providers, module_table, owners = {}, {}, collections.defaultdict(set)
        right_rows = {row[0]: row[1:] for row in tables[1]}
        for p, *parts in tables[0]:
            if tuple(parts) == right_rows.get(p):
                key = parts[0]
                module_table[p] = module_status(parts, (left or {}).get(p), self.modules.get(key, []), active, providers)
                if covered and p not in bad_a | bad_b | different:
                    for value in left[p]:
                        if value.endswith("/"):
                            self.anomalies.append([rid, label, "空定义名", self.token(p), self.token(value[:-1]), ""])
                        owners[value].add(p)
        for value, packages in owners.items():
            if len(packages) > 1 and any(not p.startswith("ludeon.") for p in packages):
                self.anomalies.append([rid, label, "同类同名定义", "|".join(map(self.token, sorted(packages))),
                                       self.token(value.partition("/")[0]), self.token(value.partition("/")[2])])
        for side in ("Owner", "Friend"):
            for n, line in enumerate(lines(run/side/"output.log"), 1):
                warning = re.search(r"\bWARN\s+Could not resolve cross-reference(?:: No| to)\s+([\w.]+) named\s+([\w.]+)", line)
                if warning:
                    self.references.append([rid, label, side, n, self.token(warning[1]), self.token(warning[2])])
        self.runs.append([rid, label, scenario, state, sum(map(len, (left or {}).values())),
                          sum(map(len, (right or {}).values())), len(bad_a | bad_b | different), seen, grass])
        return left, right, bad_a | bad_b | different, module_table, targeted

    def observe(self, rid, label, key, p, scenario, same, state, a, context):
        left, right, bad, module_table, targeted = context
        defs = left.get(p) if left is not None else None
        verified = same and defs is not None and right is not None and p not in bad
        detail = ("异常" if p in bad else "逐项一致" if verified else "仅摘要" if same else "缺同场证据")
        module, files = module_table[p] if same else ("无同场指纹", "")
        types = collections.Counter(d.partition("/")[0] for d in defs or [] if verified)
        domains = sorted({BY_TYPE.get(t.split(".")[-1], "其他定义") for t in types})
        completed = state.startswith(("场景通过", "完成，"))
        specific = targeted.get(p, "")
        if verified and completed and not specific:
            specific = next((targeted[thing] for d in defs if d.startswith("Verse.ThingDef/")
                             and (thing := d.partition("/")[2]) in targeted), "")
        category = ("该项专测" if completed and specific else "同场断言" if completed else "未完成")
        key_text = self.token(key)
        self.rows.append([rid, label, key_text, detail, a[1] if same else "", a[2] if same else "", module,
                          "|".join(self.token(name) for name in files.split("|")), "|".join(domains),
                          "|".join(self.token(t) + "=" + str(n) for t, n in sorted(types.items())),
                          scenario, category, specific if completed else ""])
        self.per_item[key].append((rid, verified, same and int(a[2]) > 0, module == "模块与定义复算相符",
                                   completed, category == "该项专测", domains, detail, module,
                                   same and int(a[1]) > 0, same))

    def export(self, out):
        save(out/"definition-notes.csv", "运行 清单 线索 涉及包 类型 名称", self.anomalies)
        save(out/"reference-warnings.csv", "运行 清单 端 日志行 类型 名称", self.references)
        save(out/"runtime-runs.csv", "运行 清单 场景 定义核对 房主含本体定义 客机含本体定义 异常包数 运行计数标记端数 草地夹具", self.runs)
        save(out/"runtime-pairs.csv", "运行 清单 工坊ID 定义核对 定义数 程序集数 当前模块复核 匹配程序集 定义类型分组 类型及数量 场景 玩法证据 专项断言", self.rows)
        summary = collections.Counter()
        summary["blankDefNames"] = sum(x[2] == "空定义名" for x in self.anomalies)
        summary["referenceWarnings"] = len(self.references)
        rows, domains = [], collections.defaultdict(collections.Counter)
        for key in self.inventory:
            values = self.per_item[key]
            flags = [sum(x[i] for x in values) for i in range(1, 6)]
            for name, val in zip(("defsCompared", "assembliesLoaded", "modulesVerified", "completed", "targeted"), flags):
                summary[name] += int(bool(val))
            verified_run = next((x[0] for x in reversed(values) if x[1] and x[4]), "")
            summary["definitionsAndScene"] += int(bool(verified_run))
            summary["nonemptyDefinitions"] += int(any(x[6] for x in values))
            has_defs = any(x[9] for x in values)
            has_asms = bool(flags[1])
            kind = ("定义及程序集" if has_asms and has_defs else "有定义无程序集" if has_defs else
                    "有程序集无定义" if has_asms else "均为零" if any(x[10] for x in values) else "缺同场证据")
            tags = {d for x in values for d in x[6]}
            for group in tags | {kind}:
                domains[group]["count"] += 1
                domains[group]["completed"] += int(any(x[4] and (group == kind or group in x[6]) for x in values))
                domains[group]["specific"] += int(any(x[5] and (group == kind or group in x[6]) for x in values))
            hint = resource_candidates(self.source, key, self.inventory[key]) if kind == "均为零" else ""
            rows.append([self.token(key), *flags, verified_run, "|".join(sorted(tags)),
                         *(values[-1][7:9] if values else ("未取得", "未取得")), kind, hint])
        save(out/"runtime.csv", "工坊ID 明细相同次数 程序集实载次数 模块复算次数 场景完成次数 专项断言次数 最近明细一致且完成 定义类型分组 最近明细 最近模块复核 历次双端实载类型 零定义零程序集包静态目录", rows)
        save(out/"runtime-types.csv", "分类 目录数 至少一次场景完成 含模组专有断言",
             ([tag, counts["count"], counts["completed"], counts["specific"]] for tag, counts in sorted(domains.items())))
        return dict(summary)
