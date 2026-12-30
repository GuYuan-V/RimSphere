"""Inspect an isolated -quicktest. Initialization alone never proves a playable map."""
import argparse
import json
from pathlib import Path
import re
from xml.etree import ElementTree as ET

from control import audit
from report import DUPLICATE, lines, scrub, records, save

OBSERVER = 'local.regression.mapcheck'
EVENT = re.compile(r'\[MapCheck\] (advanced )?home=(-?\d+) colonists=(\d+) tick=(\d+)')
FAILED = re.compile(
    r'Error in GenStep|Error while generating map|Exception from (?:long|asynchronous) event|'
    r'Exception (?:while|when) (?:initializing|generating|creating|starting)|'
    r'Exception (?:ticking|in Verse\.Root)|Could not generate map|'
    r'Failed to generate|Error while resolving symbol|Error while generating pawn|'
    r'Unhandled exception|Fatal error|System\.AccessViolationException|'
    r'System\.(?:MissingMethod|NullReference|TypeLoad)Exception', re.I)


def inspect(log, expected, observer):
    args = False
    init = None
    actual = []
    collecting = False
    errors, failures, stages, invalid = [], [], [], []
    for n, line in enumerate(lines(log), 1):
        if 'Command line arguments:' in line:
            args = '-quicktest' in line and not re.search(r'-(?:Headless|CoopLab|QuitAfterBoot)',line,re.I)
        if 'Initializing new game with mods:' in line:
            if init:
                invalid.append('检测到多次建图初始化')
            init, collecting = n, True
            continue
        if collecting:
            entry = re.match(r'^\s*-\s+([^\s]+)',line)
            if entry:
                actual.append(entry[1].lower())
                continue
            collecting = False
        if re.search(r'\b(?:ERROR|FATAL)\b', line) and DUPLICATE not in line:
            errors.append(n)
        if (init and FAILED.search(line)) or re.search(r'Exception from (?:long|asynchronous) event',line):
            if len(failures) < 30:
                failures.append([n,scrub(line[:450])])
        if observer and init:
            m=EVENT.search(line)
            if m:
                stages.append(dict(line=n,advanced=bool(m[1]),map=int(m[2]),colonists=int(m[3]),tick=int(m[4])))
    if not args:
        invalid.append('未确认渲染模式下单独运行 -quicktest')
    if init and actual != expected:
        invalid.append('建图日志实载顺序与请求不一致')
    if any(x.startswith('rimsphere.') for x in actual):
        invalid.append('对照实载包含联机或探针')
    ready = len(stages)==2 and not stages[0]['advanced'] and stages[1]['advanced'] and (
        stages[1]['tick']-stages[0]['tick']>=120 and stages[0]['map']==stages[1]['map']
        and min(x['colonists'] for x in stages)>0)
    return dict(initLine=init,loaded=actual,errors=errors[:100],failures=failures,stages=stages,
                mapAndTicks=ready,invalid=invalid)


def check(run, profile, pair, code, stop, observer):
    summary=audit(run,pair,profile,code,observer=OBSERVER if observer else '',
                  observed_stop=stop=='sample-end')
    expected=[x.text.strip().lower() for x in ET.parse(run/'Owner/Config/ModsConfig.xml').findall('./activeMods/li')]
    evidence=inspect(run/'Owner/output.log', expected, observer)
    summary.update(evidence,stop=stop,observer=observer)
    summary['notes'].extend(evidence['invalid'])
    # A frame associated with multiplayer can occur in the paired game's
    # stack even when the same exception also occurs without the mod.
    shared=[]
    if pair and not evidence['invalid']:
        for row in records(run/'paired.csv'):
            if int(row['对照次数']) and (int(row['房主次数']) or int(row['客机次数'])) and DUPLICATE not in row['归一错误']:
                shared.append([row[x] for x in ('对照行号','房主行号','客机行号','含RimSphere','归一错误')])
    save(run/'shared-signatures.csv','对照行号 房主行号 客机行号 堆栈含联机 同签名记录',shared)
    summary['sharedErrorSignatures']=len(shared)
    if stop=='timeout':
        status='TIMEOUT'
    elif code and stop=='process-exit':
        status='CRASH'
    elif summary['notes']:
        status='INVALID'
    elif evidence['failures']:
        status='GENERATION_ERROR'
    elif evidence['mapAndTicks']:
        status='REVIEW' if evidence['errors'] else 'PASS'
    elif evidence['stages']:
        status='MAP_ONLY'
    elif evidence['initLine']:
        status='INIT_ONLY'
    else:
        status='NO_INIT'
    summary.update(status=status,scope='隔离单机 -quicktest。PASS 和 REVIEW 均要求家园地图、殖民者以及至少 120 个游戏刻。REVIEW 有其他报错。建图异常优先记 GENERATION_ERROR，即使进图也保留 mapAndTicks 证据。错误对照见 paired.csv。')
    payload=json.dumps(summary,ensure_ascii=False,indent=2)+'\n'
    for name in ('play.json','control.json'):
        (run/name).write_text(payload,encoding='utf8')
    return summary


if __name__=='__main__':
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument('run',type=Path)
    cli.add_argument('--list',type=Path,required=True)
    cli.add_argument('--pair',type=Path)
    cli.add_argument('--exitcode',type=int,required=True)
    cli.add_argument('--stop',required=True,choices=['process-exit','sample-end','timeout'])
    cli.add_argument('--observer',action='store_true')
    a=cli.parse_args()
    result=check(a.run,a.list,a.pair,a.exitcode,a.stop,a.observer)
    print(result['status'],result['initLine'],result['stages'],result['notes'])
    if result['status'] not in ('PASS','REVIEW'):
        raise SystemExit(2)
