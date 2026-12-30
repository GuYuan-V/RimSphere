"""Create and verify a candidate ModsConfig.xml in obj/. Never edit the source profile."""
import argparse
import collections
import hashlib
import json
import re
import sys
from pathlib import Path
from xml.etree import ElementTree as ET
from xml.sax.saxutils import escape

from plan import CORE, GAME, HARMONY, OUTPUT, read_mod

SOURCE=Path.home()/"AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios/Config/ModsConfig.xml"
RIM="rimsphere.multiplayer"
LOCAL_PROBE="rimsphere.localprobe"
ROOT=OUTPUT.parents[1]
ACTIVE=re.compile(rb"(<activeMods(?:\s[^>]*)?>)(.*?)(</activeMods>)",re.S)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def save_new(path, payload):
    if path.exists() and path.read_bytes()==payload:
        return
    # Exclusive creation keeps existing presets and possible aliases to user files intact.
    with path.open("xb") as handle:
        handle.write(payload)


def selected_ids(profile,inventory):
    identifiers=[x.strip().lower() for x in profile.read_text(encoding="utf-8-sig").splitlines() if x.strip()]
    if not identifiers:
        raise ValueError("启用清单为空")
    errors=[]
    warnings=[]
    duplicates=[p for p,n in collections.Counter(identifiers).items() if n>1]
    if duplicates:
        errors.append("包名重复 "+", ".join(duplicates))
    missing=set([CORE,HARMONY])-set(identifiers)
    if missing:
        errors.append("缺少本体或 Harmony "+", ".join(sorted(missing)))
    if LOCAL_PROBE in identifiers:
        errors.append("候选名单不得包含自动探针")
    selected={}
    if profile.with_suffix(".json").is_file():
        selected=read(profile.with_suffix(".json")).get("workshop",{})
    if profile.with_suffix(".ids").is_file():
        keys=profile.with_suffix(".ids").read_text(encoding="utf-8-sig").splitlines()
        if any(k not in inventory for k in keys):
            errors.append("目录清单含未登记工坊项")
        else:
            lookup={inventory[k]["package"]:k for k in keys}
            if len(lookup)!=len(keys) or selected and selected!=lookup:
                errors.append("工坊映射与目录清单不匹配")
            selected=lookup
    available=collections.defaultdict(list)
    for key,m in inventory.items():
        available[m["package"]].append(key)
    if selected and set(selected)!=set(identifiers)-set(GAME)-{RIM}:
        errors.append("配套目录映射与启用清单不匹配")
    selected=selected.copy()
    for p in identifiers:
        if p in GAME or p==RIM:
            continue
        if p not in selected and len(available[p])==1:
            selected[p]=available[p][0]
        if p not in selected or selected[p] not in available[p]:
            errors.append("无有效工坊路径或同名未选择 "+p)
        elif len(available[p])>1:
            key=selected[p]
            if key=="3819799478":
                warnings.append("Aoba 3819799478 须先在隔离游戏 Mods/3819799478 准备同名本地副本，并复核实际加载目录。单靠 XML 无法优先指定工坊重号。")
            else:
                warnings.append(f"重号 {p} 请求 {key}，须核对实际加载目录。")
    names=[p for p in identifiers if p!=RIM]+[RIM]
    if "ferny.loadthemlast" in names:
        for p in ("sk.noambient","vr.missilegirl"):
            if p in names:
                names.remove(p)
                names.append(p)
    return names,selected,errors,warnings


def verify_order(names,selected,inventory,root,allowed=None):
    errors,warnings=[],[]
    allowed=allowed or {}
    if not isinstance(allowed,dict) or any(
        key not in selected.values() or not deps or deps!=sorted(inventory[key]["missing"])
        for key,deps in allowed.items()
    ):
        raise ValueError("缺前置试载记录不匹配当前清单")
    index={name:i for i,name in enumerate(names)}
    def before(a,b,hard):
        if a in index and b in index and index[a]>=index[b]:
            (errors if hard else warnings).append(f"加载顺序 {a} 应先于 {b}")
    before(HARMONY,CORE,True)
    game=[p for p in GAME if p in index]
    for a,b in zip(game,game[1:]):
        before(a,b,True)
    for package,key in selected.items():
        if key not in inventory or package not in index:
            continue
        path=(root/key).resolve()
        if not path.is_relative_to(root.resolve()):
            errors.append(f"{key} 超出工坊目录")
            continue
        try:
            m=read_mod(path,key)
        except (OSError,ValueError,ET.ParseError) as exc:
            errors.append(f"{key} 工坊元数据不可用 {exc}")
            continue
        if m["package"]!=package:
            errors.append(f"{key} 包名已改变")
        if key in allowed and sorted(p for p in m["deps"] if p not in index)!=allowed[key]:
            errors.append(f"{key} 缺前置记录已经改变")
        for dep in m["deps"]:
            if dep not in index:
                if dep in allowed.get(key,()):
                    warnings.append(f"{key} {package} 缺前置 {dep}，按清单试载，须复核实际功能")
                else:
                    errors.append(f"{package} 缺前置 {dep}")
            before(dep,package,True)
        for q in m["conflicts"]:
            if q in index:
                errors.append(f"{package} 与 {q} 互斥")
        for q in m["forceBefore"]:
            before(package,q,True)
        for q in m["forceAfter"]:
            before(q,package,True)
        for q in m["before"]:
            before(package,q,False)
        for q in m["after"]:
            before(q,package,False)
    return errors,warnings


def replace(raw,names):
    original=ET.fromstring(raw)
    if original.tag!="ModsConfigData" or len(original.findall("./activeMods"))!=1:
        raise ValueError("原始文件必须是带唯一 activeMods 的 ModsConfigData")
    matches=list(ACTIVE.finditer(raw))
    if len(matches)!=1:
        raise ValueError("不支持该编码或 activeMods 布局")
    match=matches[0]
    nl="\r\n" if b"\r\n" in raw else "\n"
    rows=[f"    <li>{escape(p)}</li>" for p in names]
    payload=raw[:match.start(2)]+(nl+nl.join(rows)+nl+"  ").encode("utf8")+raw[match.end(2):]
    result=ET.fromstring(payload)
    if [e.text for e in result.findall("./activeMods/li")]!=names:
        raise ValueError("生成的包名清单不一致")
    for doc in (original,result):
        doc.remove(doc.find("./activeMods"))
    if ET.tostring(original)!=ET.tostring(result):
        raise ValueError("检测到 activeMods 之外的内容变化")
    return payload


def export(profile,plan,source,output):
    if not output.resolve().is_relative_to(ROOT.resolve()) or output.resolve()==source.resolve():
        raise ValueError("只能写入项目 obj 下的新文件")
    inventory=read(plan/"manifest.json")
    ws=Path(read(plan/"summary.json")["root"])
    proposals,selected,errors,warnings=selected_ids(profile,inventory)
    allowed=read(profile.with_suffix(".json")).get("allowMissing",{}) if profile.with_suffix(".json").is_file() else {}
    bad,soft=verify_order(proposals,selected,inventory,ws,allowed)
    errors.extend(bad)
    warnings.extend(soft)
    if errors:
        raise ValueError("\n".join(dict.fromkeys(errors)))
    raw=source.read_bytes()
    payload=replace(raw,proposals)
    summary=dict(profile=profile.name,workshopCount=len(selected),total=len(proposals),
                 sourceSha256=hashlib.sha256(raw).hexdigest(),candidateSha256=hashlib.sha256(payload).hexdigest(),
                 warnings=list(dict.fromkeys(warnings)),legacy=[k for k in selected.values() if not inventory[k]["native"]],
                 workshop=selected,scope="仅验证目录、声明依赖、顺序和配置结构，未证明实际启动或联机通过。")
    if allowed:
        summary["allowMissing"]=allowed
    output.parent.mkdir(parents=True,exist_ok=True)
    save_new(output,payload)
    if source.read_bytes()!=raw or output.read_bytes()!=payload:
        raise ValueError("写入期间文件发生变化")
    save_new(output.with_suffix(".audit.json"),(json.dumps(summary,ensure_ascii=False,indent=2)+"\n").encode("utf8"))
    return summary


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--list",dest="profile",type=Path,required=True)
    cli.add_argument("--plan",type=Path,default=OUTPUT)
    cli.add_argument("--source",type=Path,default=SOURCE)
    cli.add_argument("--output",type=Path)
    opts=cli.parse_args()
    destination=opts.output or OUTPUT/"enabled"/opts.profile.stem/"ModsConfig.xml"
    try:
        info=export(opts.profile,opts.plan,opts.source,destination)
    except (ValueError,OSError,ET.ParseError) as exc:
        print(str(exc),file=sys.stderr)
        raise SystemExit(2)
    print(destination,info["workshopCount"],"workshop",info["total"],"total",len(info["legacy"]),"legacy")
    for note in info["warnings"]:
        print("WARN",note)
