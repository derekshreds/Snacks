#!/usr/bin/env python3
"""Fetch a small, attributed demo catalog. No recordings or audio previews are downloaded."""
import json, time, urllib.request, urllib.parse, urllib.error, email.utils
from pathlib import Path
ROOT = Path(__file__).resolve().parent
UA = 'SnacksDemo/0.1 (https://github.com/derekshreds/Snacks)'
last = 0.0
albums = [
 ('Daft Punk', 'Random Access Memories'), ('Khruangbin', 'Con Todo el Mundo'),
 ('The Weeknd', 'After Hours'), ('Radiohead', 'In Rainbows'),
 ('Tyler, the Creator', 'IGOR'), ('Beyoncé', 'RENAISSANCE'),
 ('Massive Attack', 'Mezzanine'), ('Kendrick Lamar', 'To Pimp a Butterfly'),
 ('Rosalía', 'MOTOMAMI'), ('Bonobo', 'Migration'),
]
def get(url, binary=False):
 global last
 for attempt in range(3):
  time.sleep(max(0, 1.1 - (time.monotonic()-last)))
  last=time.monotonic()
  try:
   req=urllib.request.Request(url, headers={'User-Agent':UA,'Accept':'application/json' if not binary else 'image/*'})
   with urllib.request.urlopen(req, timeout=25) as r:
    value=r.read(8*1024*1024+1)
    if len(value)>8*1024*1024: raise RuntimeError('Response exceeds 8MiB')
    return value if binary else json.loads(value)
  except urllib.error.HTTPError as error:
   if error.code not in (429,503) or attempt==2: raise
   header=error.headers.get('Retry-After','')
   try: delay=float(header)
   except ValueError:
    try: delay=max(0,email.utils.parsedate_to_datetime(header).timestamp()-time.time())
    except Exception: delay=10*(attempt+1)
   time.sleep(max(delay,2**attempt))
 raise RuntimeError('Request failed')
def mb(path):return 'https://musicbrainz.org/ws/2/'+path+('&' if '?' in path else '?')+'fmt=json'
records=json.loads((ROOT/'fixtures/music.json').read_text()) if (ROOT/'fixtures/music.json').exists() else []
(ROOT/'artwork').mkdir(exist_ok=True)
for artist, album in albums:
 if any(r['artist']==artist and r['album'].casefold()==album.casefold() for r in records): continue
 try:
  q=urllib.parse.urlencode({'query':f'releasegroup:"{album}" AND artist:"{artist}"','limit':5})
  results=get(mb('release-group/?'+q))['release-groups']
  match=next((r for r in results if r['title'].casefold()==album.casefold() and r.get('primary-type')=='Album'),None)
  if not match: raise RuntimeError('No exact album match')
  group=get(mb('release-group/'+match['id']+'?inc=genres+releases'))
  releases=[r for r in group.get('releases',[]) if r.get('title','').casefold()==album.casefold()]
  releases.sort(key=lambda r:(r.get('status')!='Official',r.get('country') not in ('US','XW','GB'),r.get('date','9999')))
  if not releases: raise RuntimeError('No matching release')
  release=get(mb('release/'+releases[0]['id']+'?inc=recordings+artist-credits'))
  tracks=[]
  for disc in release.get('media',[]):
   for track in disc.get('tracks',[]):
    tracks.append({'title':track['title'],'trackNumber':track.get('position',len(tracks)+1),'discNumber':disc.get('position',1),'durationSeconds':round((track.get('length') or track.get('recording',{}).get('length') or 180000)/1000)})
  if not tracks: raise RuntimeError('No track metadata')
  covers=get('https://coverartarchive.org/release-group/'+match['id'])
  image=next(i for i in covers.get('images',[]) if i.get('front'))
  image_url=image.get('thumbnails',{}).get('500') or image.get('thumbnails',{}).get('large') or image['image']
  cover_name='music-'+match['id']+'.jpg'
  (ROOT/'artwork'/cover_name).write_bytes(get(image_url,True))
  record={'artist':artist,'album':group['title'],'year':int(group['first-release-date'][:4]),'releaseGroupId':match['id'],'releaseId':release['id'],'genres':[g['name'] for g in sorted(group.get('genres',[]),key=lambda x:x.get('count',0),reverse=True)[:3]],'coverFile':'artwork/'+cover_name,'coverUrl':image_url,'tracks':tracks[:3],'sourceUrls':['https://musicbrainz.org/release-group/'+match['id'],'https://musicbrainz.org/release/'+release['id'],'https://coverartarchive.org/release-group/'+match['id']]}
  records.append(record)
  (ROOT/'fixtures/music.json').write_text(json.dumps(records,ensure_ascii=False,indent=2)+'\n')
  print(f"OK {artist} — {album} ({len(tracks[:3])} demo tracks)",flush=True)
 except Exception as error:
  print(f"FAILED {artist} — {album}: {error}",flush=True)
print(f'Saved {len(records)} albums',flush=True)
if len(records)!=10: raise SystemExit(1)
