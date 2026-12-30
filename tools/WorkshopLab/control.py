"""Pair engine errors from an isolated BootProbe without RimSphere and its matching two-player run."""
import argparse
import collections
import json
import re
from pathlib import Path
from xml.etree import ElementTree as ET

from report import collect_errors, DUPLICATE, lines, save, scrub


def signature(context):
    parts=context.split(" | ")
    selected = [parts[0]]
    # Preserve causes, but ignore variable dispatch frames, source paths and offsets.
    for part in parts[1:]:
        if (part.startswith("--->") and "Exception:" in part) or re.match(r"^[.\w]+Exception:",part):
            selected.append(part)
    value = " | ".join(selected)
    for pattern, replacement in [
        (r"^\s*(?:\d{2}:\d{2}:\d{2}(?:[.]\d+)?)?\s*(?:ERROR|FATAL)\s+", ""),
        (r"\b\d{2}:\d{2}:\d{2}(?:[.]\d+)?\b", "<clock>"),
        (r"\b\d{4}[-/]\d\d[-/]\d\d\b", "<date>"),
        (r"\bProbe-[\w.-]+", "<run>"),
        (r"\b(?:Owner|Friend)\b", "<side>"),
        (r"(?i)\b0x[0-9a-f]+\b", "<address>"),
        (r"(?i)\[ref [0-9a-f]+\]", "<ref>"),
        (r"\b[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b","<guid>"),
        (r"(?i)(?:[a-z]:|<home>)[\\/].*?[\\/]steamapps[\\/]", "<steamapps>/"),
        (r"(?i)(?:[a-z]:|<home>)[\\/].*?[\\/]CoopLab[\\/]", "<lab>/"),
        (r"\s+"," "),
    ]:
        value = re.sub(pattern,replacement,value)
    return value.strip()


def audit(control, pair, profile, exitcode, *, observer="", observed_stop=False):
    original = [x.strip().lower() for x in lines(profile) if x.strip()]
    expected = [x for x in original if x!="rimsphere.example.buildingsetting"]
    if observer:
        expected.append(observer)
    if "ferny.loadthemlast" in expected:
        for p in ("sk.noambient","vr.missilegirl"):
            if p in expected:
                expected.remove(p)
                expected.append(p)
    actual=[(x.text or "").strip().lower() for x in ET.parse(control/"Owner/Config/ModsConfig.xml").findall("./activeMods/li")]
    source=control/"Owner/output.log"
    notes = []
    if not expected or expected!=actual:
        notes.append("启动后配置与请求不一致")
    if "rimsphere.multiplayer" in actual or "rimsphere.localprobe" in actual:
        notes.append("对照配置残留联机或探针")
    if exitcode != 0 and not observed_stop:
        notes.append("对照启动退出异常 "+str(exitcode))
    if not source.is_file() or not source.stat().st_size:
        notes.append("对照日志缺失")
    else:
        foundVersion=foundOverride=False
        for line in lines(source):
            foundVersion |= "RimWorld 1.7." in line
            foundOverride |= "Save data folder overridden to " in line
            if "Command line arguments:" in line and "-Headless" in line:
                notes.append("对照为无渲染模式，非渲染双端的等效对照")
            if "Successfully recovered from errors and loaded play data." in line:
                notes.append("引擎从加载失败自动恢复，实载可能不全")
        if not foundVersion or not foundOverride:
            notes.append("无版本或隔离目录证据")
    paths={"Control":source}
    if pair:
        requested = [x.strip().lower() for x in lines(pair/"workshop.txt") if x.strip()]
        if not requested or requested!=original:
            notes.append("两次请求清单不同或缺失")
        for side in ("Owner","Friend"):
            p=pair/side/"output.log"
            if not p.is_file() or not p.stat().st_size:
                notes.append(side+" 运行日志缺失")
            paths[side]=p
    entries=collections.defaultdict(lambda:collections.defaultdict(list))
    related,raw=set(),[]
    for side,path in paths.items():
        for line,hit,context in collect_errors(path):
            sig=signature(context)
            if hit:
                related.add(sig)
            entries[sig][side].append(line)
            raw.append([side,line,int(hit),sig,scrub(context)])
    rows=[]
    counts=collections.Counter()
    for sig,hits in sorted(entries.items()):
        if not pair:
            kind="仅对照"
        elif notes:
            kind="证据不足"
        elif sig in related:
            kind="含 RimSphere，待排查"
        elif not hits["Control"]:
            kind="仅双端运行出现，待排查"
        elif not (hits["Owner"] or hits["Friend"]):
            kind="仅对照出现"
        elif DUPLICATE in sig:
            kind="工坊重号已对照复现"
        else:
            kind="无联机启动可复现同签名"
        counts[kind]+=1
        rows.append([kind,int(sig in related),*(len(hits[s]) for s in ("Control","Owner","Friend")),
                     *(",".join(map(str,hits[s][:40])) for s in ("Control","Owner","Friend")),sig])
    save(control/"paired.csv","结果 含RimSphere 对照次数 房主次数 客机次数 对照行号 房主行号 客机行号 归一错误",rows)
    save(control/"errors.csv","来源 行号 含RimSphere 归一错误 原始摘要",raw)
    summary=dict(control=control.name,pair=pair.name if pair else "",list=profile.name,requested=len(expected),
                 exitCode=exitcode,notes=notes,signatures=dict(counts),totalErrors=len(raw),
                 scope="仅验证隔离启动。相同错误签名表示去掉 RimSphere 后也能触发，不代表整组玩法通过。")
    (control/"control.json").write_text(json.dumps(summary,ensure_ascii=False,indent=2)+"\n",encoding="utf8")
    return summary


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("control",type=Path)
    cli.add_argument("--list",required=True,type=Path)
    cli.add_argument("--pair",type=Path)
    cli.add_argument("--exitcode",required=True,type=int)
    args=cli.parse_args()
    result=audit(args.control,args.pair,args.list,args.exitcode)
    print(json.dumps(result,ensure_ascii=False,indent=2))
    if result["notes"]:
        raise SystemExit(2)
