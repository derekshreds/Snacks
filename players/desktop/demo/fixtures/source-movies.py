"""Prepare demo metadata/artwork from observed public TMDB pages; never fetch movie video."""
import datetime,email.utils,html,json,pathlib,re,subprocess,time
ROOT=pathlib.Path(__file__).resolve().parents[1]
MOVIES=[(693134,'dune-part-two'),(335984,'blade-runner-2049'),(157336,'interstellar'),(569094,'spider-man-across-the-spider-verse'),(414906,'the-batman'),(545611,'everything-everywhere-all-at-once'),(76341,'mad-max-fury-road'),(329865,'arrival'),(120467,'the-grand-budapest-hotel'),(129,'sen-to-chihiro-no-kamikakushi')]
OVERVIEWS={
693134:'Paul Atreides joins the Fremen on Arrakis, torn between his love for Chani and a growing campaign of revenge that could reshape the universe.',
335984:'A replicant investigator uncovers a dangerous secret and searches for a missing blade runner, questioning the foundations of his world along the way.',
157336:'Explorers travel through a newly discovered wormhole, crossing unimaginable distances in a desperate search for humanity’s future among the stars.',
569094:'Miles Morales enters a sprawling society of Spider-People, then clashes with its rules when protecting the multiverse threatens the people he loves.',
414906:'Batman follows the Riddler’s trail through Gotham, uncovering institutional corruption and unsettling connections to his own family.',
545611:'An overwhelmed woman discovers alternate versions of her life as a crisis spanning many universes threatens everything she values.',
76341:'Two rebels flee across a brutal desert wasteland, challenging a world shaped by violence and the struggle for basic resources.',
329865:'A linguist studies the language of mysterious alien visitors as frightened nations struggle to understand whether their arrival means peace or danger.',
120467:'A celebrated concierge and his young protégé become entangled in a stolen painting and a contested inheritance as Europe changes around them.',
129:'Trapped in a strange spirit world after her parents are transformed, Chihiro must find unexpected courage to bring her family home.'}
def text(value): return html.unescape(re.sub('<[^>]+>',' ',value)).strip()
def match(pattern,source,default=''):
 found=re.search(pattern,source,re.S);return text(found.group(1)) if found else default
last=0.0
def download(url,destination):
 global last
 destination=ROOT/destination
 destination.parent.mkdir(parents=True,exist_ok=True)
 if destination.exists() and destination.stat().st_size>100:return
 for attempt in range(3):
  time.sleep(max(0,1.1-(time.monotonic()-last)));last=time.monotonic()
  headers=destination.with_suffix(destination.suffix+'.headers.tmp')
  response=subprocess.run(['curl','-L','--silent','--show-error','--max-time','30','-A','Mozilla/5.0','-D',str(headers),'-w','%{http_code}',url,'-o',str(destination)],capture_output=True,text=True)
  code=int(response.stdout or 0);raw=headers.read_text() if headers.exists() else '';headers.unlink(missing_ok=True)
  if code==200:return
  destination.unlink(missing_ok=True)
  if code not in (429,503):raise RuntimeError(f'Artwork HTTP{code}: {url}')
  retry=re.findall(r'(?im)^retry-after:\s*([^\r\n]+)',raw);delay=2**attempt
  if retry:
   try:delay=max(delay,int(retry[-1]))
   except ValueError:
    try:delay=max(delay,(email.utils.parsedate_to_datetime(retry[-1])-datetime.datetime.now(datetime.timezone.utc)).total_seconds())
    except (TypeError,ValueError):pass
  time.sleep(delay)
 raise RuntimeError('Provider remained busy: '+url)
items=[]
for mid,slug in MOVIES:
 page=f'https://www.themoviedb.org/movie/{mid}-{slug}'
 download(page,f'sources/movie-{mid}.html')
 download(page+'/images/logos',f'sources/movie-{mid}-logos.html')
 source=(ROOT/f'sources/movie-{mid}.html').read_text()
 gallery=(ROOT/f'sources/movie-{mid}-logos.html').read_text()
 page=f'https://www.themoviedb.org/movie/{mid}-{slug}'
 title=match(r'property="og:title" content="([^"]+)"',source)
 year=int(match(r'<span[^>]*class="[^"]*release_date[^"]*"[^>]*>\((\d{4})\)',source))
 runtime=match(r'<span class="runtime">(.*?)</span>',source)
 hours=re.search(r'(\d+)h',runtime);minutes=re.search(r'(\d+)m',runtime)
 genresBlock=re.search(r'<span class="genres">(.*?)</span>',source,re.S).group(1)
 genres=[text(value) for value in re.findall(r'<a[^>]*>(.*?)</a>',genresBlock,re.S)]
 images=re.findall(r'property="og:image" content="([^"]+)"',source)
 posterPath='/'+images[0].split('/')[-1];backdropPath='/'+images[1].split('/')[-1]
 posterFile=f'artwork/movie-{mid}-poster.jpg';backdropFile=f'artwork/movie-{mid}-backdrop.jpg'
 posterUrl='https://image.tmdb.org/t/p/w500'+posterPath;backdropUrl='https://image.tmdb.org/t/p/w1280'+backdropPath
 cards=re.findall(r'<li[^>]+class="card compact ok"[^>]*>(.*?)</li>',gallery,re.S)
 logos=[]
 for card in cards:
  url=re.search(r'href="(https://image\.tmdb\.org/t/p/original/[^\"]+)"',card)
  if not url or not re.search(r'data-language="en"',card):continue
  path='/'+url.group(1).split('/')[-1]
  if not re.fullmatch(r'/[A-Za-z0-9_-]+\.(png|svg)',path):continue
  logos.append((0 if 'image_content false black' in card else 1,path,url.group(1)))
 logos.sort(key=lambda row:row[0]);logoPath=logos[0][1] if logos else None
 item={'tmdbId':mid,'type':'movie','title':title,'year':year,'overview':OVERVIEWS[mid],
 'runtimeMinutes':(int(hours.group(1)) if hours else 0)*60+(int(minutes.group(1)) if minutes else 0),
 'contentRating':match(r'<span class="certification">(.*?)</span>',source),'ratingCountry':'US','genres':genres,
 'posterPath':posterPath,'backdropPath':backdropPath,'posterFile':posterFile,'backdropFile':backdropFile,
 'cast':[],'trailers':[],'provenance':[page,page+'/images/logos',posterUrl,backdropUrl]}
 download(posterUrl,posterFile);download(backdropUrl,backdropFile)
 if logoPath:
  logoFile=f'artwork/movie-{mid}-logo'+pathlib.Path(logoPath).suffix
  logoUrl='https://image.tmdb.org/t/p/'+('original' if logoPath.endswith('.svg') else 'w500')+logoPath
  download(logoUrl,logoFile);item.update({'logoPath':logoPath,'logoFile':logoFile});item['provenance'].append(logoUrl)
 castBlock=source[source.find('Top Billed Cast'):]
 castBlock=castBlock.split('</ol>',1)[0]
 for card in re.findall(r'<li class="card">(.*?)</li>',castBlock,re.S)[:4]:
  identity=re.search(r'<p><a href="/person/(\d+)[^\"]*">(.*?)</a></p>',card,re.S)
  if not identity:continue
  person={'id':int(identity.group(1)),'name':text(identity.group(2)),'character':match(r'<p class="character">(.*?)</p>',card)}
  image=re.search(r'<img[^>]*src="https://media\.themoviedb\.org/t/p/[^/]+/([^\"]+)"',card)
  if image:
   profilePath='/'+image.group(1);profileFile=f'artwork/person-{person["id"]}-profile.jpg';profileUrl='https://image.tmdb.org/t/p/w185'+profilePath
   download(profileUrl,profileFile);person.update({'profilePath':profilePath,'profileFile':profileFile});item['provenance'].append(profileUrl)
  item['cast'].append(person)
 trailers=re.findall(r'data-site="YouTube" data-id="([^"]+)" data-title="([^"]+)"',source)
 if trailers:item['trailers']=[{'name':'Trailer','site':'YouTube','videoId':trailers[0][0]}]
 items.append(item)
 (ROOT/'fixtures/movies.json').write_text(json.dumps(items,indent=2,ensure_ascii=False)+'\n')
 print(f'{len(items)}/10 {title}: {year}, {item["runtimeMinutes"]} min, {item["contentRating"]}, cast{len(item["cast"])}, logo{bool(logoPath)}',flush=True)
print('All movie fixtures ready.',flush=True)
