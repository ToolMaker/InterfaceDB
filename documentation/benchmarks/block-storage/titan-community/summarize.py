# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

"""Check Titan evidence and rebuild per-workload medians using Python 3.9+."""
from collections import defaultdict
from pathlib import Path
import csv
import json
import math
import statistics
import sys

SHAPES = [(1,0), (8,0), (0,1), (0,4), (8,1), (8,4)]
if not __debug__:
    raise RuntimeError('Run without -O so verification is active.')


def providers(data):
    return ('Full', 'SecondFull' if data['Setup']=='control' else 'Community')

def verify(path):
    data = json.loads(path.read_text(encoding='utf-8-sig'))
    count, rounds, saves = data['Records'], data['Rounds'], data['SavesPerWritePhase']
    pages = data["Full"]["BlockSize"]
    assert data["Durability"] == "Durable" and data["ObjectCache"] == "MetadataOnly"
    assert data["VerifiedOnReopenPerStore"] == count
    assert data["VerifiedUpdatesPerStore"] == (rounds+1)*saves*sum(w>0 for r,w in SHAPES)
    assert data["Full"]["Edition"] == "Full"
    assert data['Setup'] in ('control','community-first','full-first')
    names = providers(data)
    if names[1]=='SecondFull':
        assert data['SecondFull']==data['Full'] and data['Community'] is None
    else:
        assert data["Community"]==dict(data["Full"], Edition="Community") and data['SecondFull'] is None
    assert pages in (4096,8192,16384)
    assert (count,rounds,saves,data['PointsPerReadPhase'])=={
        'smoke':(600,2,16,8192), 'tune':(512,4,128,262144),
        'verify':(512,10,256,524288), 'scale':(10000,6,256,524288)
    }[data['Size']]
    assert len(data['Phases']) == rounds * len(SHAPES)*2
    paired=defaultdict(dict)
    for p in data['Phases']:
        row=p['Work']
        r,w=row['Readers'],row['Writers']
        k=row['Round']
        name=row['Provider']
        assert 0<=k<rounds and (r,w) in SHAPES and name in names
        pair=paired[(r,w,k)]
        assert name not in pair
        assert p['Position'] == (k + SHAPES.index((r,w)) + names.index(name))%2
        pair[name]=p
        assert row['ElapsedMs']>0
        nwrite = saves if w else 0
        assert row['Saves']==nwrite
        assert 0 <= p['SharedFlushes']<=p['Commits']<=nwrite
        if w:
            assert p['Commits']>0 and p['BytesAppended']>=p['Commits']*pages
            assert p['BytesAppended']%pages==0 and row['Save']['Samples']==nwrite

        else:
            assert p['BytesAppended']==0 and row['Reads']==data['PointsPerReadPhase']
        assert min(p['Pauses'],p['Deferred'],p['PausedMs'])>=0
        if name!="Community": assert not (p['Pauses'] or p['PausedMs'] or p['Deferred'])
        elif data['Size'] in ('verify','scale'):
            assert p['Pauses']>0 and p['PausedMs']>0 and p['Deferred'] >= p['Pauses']
        assert (row['Reads']>0)==bool(r)
        if r:
            # Each worker samples call 0, 31, 62, ...
            samples=row['SampledRead']['Samples']
            assert row['Reads'] <= samples*data['ReadSampleStride'] < row['Reads']+r*data['ReadSampleStride']
        for op in ['Read','Save']:
            assert math.isclose(row[op+'Rate'],row[op+'s']*1000/row['ElapsedMs'],rel_tol=1e-12)
    assert len(paired)==rounds*len(SHAPES)
    assert all(set(p)==set(names) for p in paired.values())
    return data,paired

def summary(data,paired):
    names=providers(data)
    for r,w in SHAPES:
        for op,workers in [('Read',r),('Save',w)]:
            if not workers: continue
            pairs=[paired[r,w,i] for i in range(data['Rounds'])]
            rate=lambda row: row['Work'][op+'Rate']
            ratios=[100*rate(p[names[1]])/rate(p['Full']) for p in pairs]
            low,mid,high=statistics.quantiles(ratios,n=4,method='inclusive')
            row=dict(comparison=names[1],mode=data['Size'],records=data['Records'],blockKiB=data['Full']['BlockSize']//1024,
                     pairs=len(pairs),readers=r,writers=w,operation=op,
                     medianPercent=round(mid,3),q1Percent=round(low,3),q3Percent=round(high,3),
                     minPercent=round(min(ratios),3),maxPercent=round(max(ratios),3))
            for name in names:
                timed=[p[name] for p in pairs]
                def med(fn): return round(statistics.median(map(fn,timed)),4)
                row[name+'PerSecond']=med(rate)
                lat = 'SampledRead' if op=='Read' else 'Save'
                row[name+'MedianUs']=med(lambda q:q['Work'][lat]['MedianUs'])
                row[name+'P95Us']=med(lambda q:q['Work'][lat]['P95Us'])
                row[name+'P99Us']=med(lambda q:q['Work'][lat]['P99Us'])
                row[name+'MaxUs']=round(max(q['Work'][lat]['MaxUs'] for q in timed),4)
                row[name+'Pauses']=med(lambda q:q['Pauses'])
                row[name+'Deferred']=med(lambda q:q['Deferred'])
                row[name+'PausedPct']=med(lambda q:100*q['PausedMs']/q['Work']['ElapsedMs'])
                row[name+'SharedFlushes']=med(lambda q:q['SharedFlushes']) if op=='Save' else ''
                row[name+'Operations']=sum(p['Work'][op+'s'] for p in timed)
                row[name+'WaveMs']=med(lambda q:q['Work']['ElapsedMs'])
                row[name+'Commits']=med(lambda q:q['Commits']) if op=='Save' else ''
                row[name+'AppendedBytes']=med(lambda q:q['BytesAppended']) if op=='Save' else ''
            # All paired percentages are computed within a phase, before taking medians.
            row['medianOfRatesPercent']=round(100*row[names[1]+'PerSecond']/row['FullPerSecond'],3)
            row['within45to55']=sum(45<=v<=55 for v in ratios)
            yield row

def read_results(paths):
    series={}
    separate=[]
    for path in paths:
        data,paired=verify(path)
        if data['Size']=='smoke':
            continue
        for row in summary(data,paired):
            separate.append(dict(source=path.name,setup=data['Setup'],**row))
        key=(data['Size'],data['Full']['BlockSize'],providers(data))
        if key not in series:
            series[key]=(dict(data,Rounds=0),{})
        total,merged=series[key]
        for prop in ['Full','Community','SecondFull','Records','Durability','ObjectCache',
                     'ReadSampleStride','SavesPerWritePhase','PointsPerReadPhase',
                     'FrameworkDescription','OSDescription','ProcessorCount']:
            assert data[prop]==total[prop], (path,prop)
        for (r,w,i),pair in paired.items():
            merged[r,w,i+total['Rounds']]=pair
        total['Rounds']+=data['Rounds']
    rows=[]
    for group in sorted(series):
        rows.extend(summary(*series[group]))
    return rows,separate


def save_csv(path,rows):
    columns=list(dict.fromkeys(k for row in rows for k in row))
    with path.open('w', encoding='utf8', newline='') as f:
        writer=csv.DictWriter(f, columns,lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)


if __name__=='__main__':
    root=Path(sys.argv[1]) if len(sys.argv)>1 else Path(__file__).resolve().parent
    paths=sorted(root.glob('titan-*.json'))
    if not paths:
        raise SystemExit('This directory has no titan-*.json results.')
    rows,separate=read_results(paths)
    if rows:
        save_csv(root/'comparison.csv',rows)
        save_csv(root/'per-process.csv',separate)
    print(f'Validated {len(paths)} runs and {len(rows)} comparison rows.')
