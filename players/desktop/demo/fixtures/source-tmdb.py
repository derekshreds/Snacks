#!/usr/bin/env python3
"""Enrich the demo fixtures from public TMDB pages for a 4K-correct Home. Manual authoring tool; never fetches video.

Reads fixtures/movies.json and fixtures/tv.json (made by source-movies.py and the original TV pass) and adds or upgrades,
per title: tagline, release / first-air date, last-air date and status (shows), TMDB user score (voteAverage /
voteCount), directors and creators (crew), the poster, backdrop and title logo at TMDB's `original` size, up to three
backdrops without burned-in text (`textlessBackdropFiles`, TMDB language "No Language"), h632 cast portraits and, for
shows, `seasons[].episodes[]` (season 1, plus every season demo/media-plan.json has a file for) with original-size
stills for the episodes the demo plays. Curated fields are kept: overviews (brief original paraphrases), US ratings,
cast, trailers. Episode overviews are original paraphrases kept in EPISODE_OVERVIEWS below; TMDB's text is never
copied into a fixture.

    python3 demo/fixtures/source-tmdb.py            fetch what is missing (pages are cached in demo/sources/)
    python3 demo/fixtures/source-tmdb.py --prune    also delete artwork files no fixture references any more
    --dump-overviews FILE                           write TMDB's episode texts (for writing paraphrases) to FILE

At most one request every 1.1 seconds; 429/503 answers honour Retry-After. Re-running only fetches what is missing.
"""
import datetime, email.utils, html, json, pathlib, re, struct, subprocess, sys, time

ROOT = pathlib.Path(__file__).resolve().parents[1]
ARTWORK = ROOT / 'artwork'
SOURCES = ROOT / 'sources'
CREW_JOBS = ('Director', 'Screenplay', 'Writer', 'Creator')   # the jobs the server keeps (MetadataLimits.CrewJobs)
MAX_IMAGE_BYTES = 20 * 1024 * 1024                              # the server refuses larger images
MAX_IMAGE_PIXELS = 40_000_000
TEXTLESS_PER_TITLE = 3
RETRIEVED = datetime.date.today().isoformat()

# Original one- or two-sentence paraphrases for the episodes the demo has files for (demo/media-plan.json).
EPISODE_OVERVIEWS = {
    (95396, 1, 1): "A sudden promotion puts Mark in charge of a Lumon team whose office memories are cut off from their lives outside.",
    (95396, 1, 2): "Helly's training in macrodata refinement gets off to a rocky start, while Mark spends his day off with an old colleague who will not stay away.",
    (95396, 1, 3): "A team outing fails to calm Helly, and an ailing Petey tries to warn Mark about what Lumon is hiding.",
    (95396, 2, 1): "Mark is back on the severed floor, but much has changed, and news from the outside world starts to slip in.",
    (83867, 1, 1): "Cassian's hunt for clues about where he came from ends in a deadly confrontation that puts a price on his head.",
    (100088, 1, 1): "As a fungal outbreak tears through the world in 2003, Joel fights to get his family out. Twenty years on, he and Tess "
                    "survive inside a harsh quarantine zone when rebels ask them to move a girl unlike any other.",
    (100088, 1, 2): "Joel, Tess and Ellie cross the ruins of Boston, where the infected still rule the streets, decades after a scientist "
                    "first grasped how bad the outbreak would be.",
    (94605, 1, 1): "After a raid on wealthy Piltover goes wrong, sisters Vi and Powder bring trouble down on the undercity of Zaun.",
    (66732, 1, 1): "A boy disappears on his way home in a small Indiana town, while a secret government laboratory nearby hides something sinister.",
    (136315, 1, 1): "Carmy tries to bring fine-dining discipline to his late brother's sandwich shop, and hires a gifted young cook when the staff push back.",
    (136315, 1, 2): "An unannounced health inspection exposes how fragile the restaurant really is, and Carmy and Richie finally clash.",
    (136315, 2, 1): "Turning the shop into a new restaurant proves bigger than anyone thought, and the crew has to work out a plan.",
    (126308, 1, 1): "A foreign ship runs aground near a Japanese fishing village just as Lord Toranaga finds his rivals in Osaka closing in.",
    (70523, 1, 1): "When a boy vanishes from the small town of Winden in 2019, old fears and a troubled local history resurface.",
    (63639, 1, 1): "Near Saturn, an ice hauler's crew answers a distress call from an abandoned ship, while a detective on Ceres quietly "
                   "takes on the case of a missing heiress.",
    (74313, 1, 1): "A journey across the world's seas shows how the life beneath their surface is connected.",
}

# ---------------------------------------------------------------------------------------------------------------------
# Paced fetching
# ---------------------------------------------------------------------------------------------------------------------
last = 0.0
requests = 0


def fetch(url, destination):
    """Downloads url to destination (skipped when it already exists), one request per 1.1 s, honouring Retry-After."""
    global last, requests
    if destination.exists() and destination.stat().st_size > 100:
        return False
    destination.parent.mkdir(parents=True, exist_ok=True)
    partial = destination.with_name(destination.name + '.partial')
    headers = destination.with_name(destination.name + '.headers.tmp')
    for attempt in range(4):
        time.sleep(max(0.0, 1.1 - (time.monotonic() - last)))
        last = time.monotonic()
        requests += 1
        result = subprocess.run(['curl', '-L', '--silent', '--show-error', '--max-time', '90', '-A', 'Mozilla/5.0',
                                 '-D', str(headers), '-w', '%{http_code}', url, '-o', str(partial)],
                                capture_output=True, text=True)
        code = int(result.stdout or 0)
        raw = headers.read_text(errors='replace') if headers.exists() else ''
        headers.unlink(missing_ok=True)
        if code == 200:
            partial.replace(destination)
            return True
        partial.unlink(missing_ok=True)
        if code not in (429, 503):
            raise RuntimeError(f'HTTP {code}: {url}')
        delay = 2 ** attempt
        retry = re.findall(r'(?im)^retry-after:\s*([^\r\n]+)', raw)
        if retry:
            try:
                delay = max(delay, int(retry[-1]))
            except ValueError:
                try:
                    delay = max(delay, (email.utils.parsedate_to_datetime(retry[-1]) - datetime.datetime.now(datetime.timezone.utc)).total_seconds())
                except (TypeError, ValueError):
                    pass
        time.sleep(delay)
    raise RuntimeError('Provider remained busy: ' + url)


def page(url, name):
    path = SOURCES / (name + '.html')
    fetch(url, path)
    return path.read_text(errors='replace')


def image_size(path):
    """(width, height) of a JPEG or PNG file, read from its header."""
    data = path.read_bytes()
    if data[:8] == b'\x89PNG\r\n\x1a\n':
        return struct.unpack('>II', data[16:24])
    if data[:2] != b'\xff\xd8':
        raise ValueError(f'{path.name} is not a JPEG or PNG')
    index = 2
    while index < len(data) - 9:
        if data[index] != 0xFF:
            index += 1
            continue
        marker = data[index + 1]
        if marker in (0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF):
            height, width = struct.unpack('>HH', data[index + 5:index + 9])
            return width, height
        if marker in (0xD8, 0x01) or 0xD0 <= marker <= 0xD7:
            index += 2
            continue
        index += 2 + struct.unpack('>H', data[index + 2:index + 4])[0]
    raise ValueError(f'{path.name}: no JPEG frame header')


def tmdb_image(size, tmdb_path, file_name, provenance):
    """Downloads https://image.tmdb.org/t/p/<size><tmdb_path> to artwork/<file_name>; returns the fixture-relative path."""
    if not re.fullmatch(r'/[A-Za-z0-9_-]+\.(jpg|png)', tmdb_path or ''):
        raise ValueError(f'unexpected TMDB image path {tmdb_path!r}')
    url = f'https://image.tmdb.org/t/p/{size}{tmdb_path}'
    destination = ARTWORK / file_name
    fetch(url, destination)
    if destination.stat().st_size > MAX_IMAGE_BYTES:
        destination.unlink()
        raise ValueError(f'{url} is larger than 20 MB')
    width, height = image_size(destination)
    if width * height > MAX_IMAGE_PIXELS:
        destination.unlink()
        raise ValueError(f'{url} is larger than 40 megapixels')
    provenance.append(url)
    return 'artwork/' + file_name, (width, height)


# ---------------------------------------------------------------------------------------------------------------------
# Page parsing
# ---------------------------------------------------------------------------------------------------------------------
def text(value):
    return re.sub(r'\s+', ' ', html.unescape(re.sub('<[^>]+>', ' ', value or ''))).strip()


def tagline(source):
    found = re.search(r'<h3 class="tagline"[^>]*>(.*?)</h3>', source, re.S)
    return text(found.group(1)) if found and text(found.group(1)) else None


def linked_data(source):
    found = re.search(r'<script type="application/ld\+json">(.*?)</script>', source, re.S)
    if not found:
        return {}
    blob = found.group(1)
    blob = blob[blob.find('{'):blob.rfind('}') + 1]
    try:
        return json.loads(blob)
    except json.JSONDecodeError:
        return {}


def score(data):
    rating = data.get('aggregateRating') or {}
    value, count = rating.get('ratingValue'), rating.get('ratingCount')
    if not isinstance(value, (int, float)) or not 0 < value <= 10 or not isinstance(count, int) or count <= 0:
        return None, None
    return round(float(value), 3), count


def iso_date(value):
    if not value:
        return None
    found = re.match(r'(\d{4})-(\d{2})-(\d{2})', value)
    return '-'.join(found.groups()) if found else None


def us_release(source):
    found = re.search(r'<span class="release">\s*(\d{2})/(\d{2})/(\d{4})', source)
    return f'{found.group(3)}-{found.group(1)}-{found.group(2)}' if found else None


def facts_value(source, label):
    found = re.search(r'<bdi>' + re.escape(label) + r'</bdi></strong>\s*([^<]+)<', source)
    return text(found.group(1)) if found else None


def crew(source):
    people = []
    for card in re.findall(r'<li class="profile">(.*?)</li>', source, re.S):
        identity = re.search(r'<a href="/person/(\d+)[^"]*">(.*?)</a>', card, re.S)
        jobs = re.search(r'<p class="character">(.*?)</p>', card, re.S)
        if not identity or not jobs:
            continue
        for job in (part.strip() for part in text(jobs.group(1)).split(',')):
            if job in CREW_JOBS:
                people.append({'id': int(identity.group(1)), 'name': text(identity.group(2)), 'job': job})
    return people


def gallery(source):
    """Image cards of an /images/{backdrops,logos} page in page order: {path, width, height, language}."""
    cards = []
    for card in re.findall(r'<li[^>]+class="card compact[^"]*"[^>]*>(.*?)</li>', source, re.S):
        original = re.search(r'href="https://image\.tmdb\.org/t/p/original(/[A-Za-z0-9_-]+\.(?:jpg|png|svg))"', card)
        size = re.search(r'>(\d+)x(\d+)</a>', card)
        language = re.search(r'data-language="([^"]*)"', card)
        if original and size:
            cards.append({'path': original.group(1), 'width': int(size.group(1)), 'height': int(size.group(2)),
                          'language': language.group(1) if language else None})
    return cards


def runtime_minutes(value):
    hours, minutes = re.search(r'(\d+)h', value or ''), re.search(r'(\d+)m', value or '')
    total = (int(hours.group(1)) if hours else 0) * 60 + (int(minutes.group(1)) if minutes else 0)
    return total or None


def episodes(source):
    found = []
    for block in re.split(r'<div class="card" data-object-id=', source)[1:]:
        number = re.search(r'data-episode-number="(\d+)"', block)
        if not number:
            continue
        title = re.search(r'<div class="episode_title">\s*<h3><a[^>]*>(.*?)</a>', block, re.S)
        still = re.search(r'src="https://media\.themoviedb\.org/t/p/[^/"]+(/[A-Za-z0-9_-]+\.jpg)"', block)
        date = re.search(r'<span class="date">([^<]+)</span>', block)
        runtime = re.search(r'<span class="runtime">([^<]+)</span>', block)
        overview = re.search(r'<div class="overview">\s*<p>(.*?)</p>', block, re.S)
        air = None
        if date:
            try:
                air = datetime.datetime.strptime(text(date.group(1)), '%B %d, %Y').date().isoformat()
            except ValueError:
                air = None
        found.append({'episodeNumber': int(number.group(1)), 'title': text(title.group(1)) if title else None,
                      'airDate': air, 'runtimeMinutes': runtime_minutes(runtime.group(1)) if runtime else None,
                      'stillPath': still.group(1) if still else None,
                      'tmdbOverview': text(overview.group(1)) if overview else None})
    return sorted({entry['episodeNumber']: entry for entry in found}.values(), key=lambda entry: entry['episodeNumber'])


def last_season_number(source):
    numbers = [int(value) for value in re.findall(r'/season/(\d+)', source)]
    return max(numbers) if numbers else None


# ---------------------------------------------------------------------------------------------------------------------
# Enrichment
# ---------------------------------------------------------------------------------------------------------------------
def backdrops(kind, ident, slug, source, main_path, provenance):
    """The main backdrop at original size, plus up to TEXTLESS_PER_TITLE textless backdrops (main first when textless)."""
    cards = gallery(source)
    main_card = next((card for card in cards if card['path'] == main_path), None)
    backdrop_file, size = tmdb_image('original', main_path, f'{kind}-{slug}-backdrop-original.jpg', provenance)
    textless = [backdrop_file] if main_card and main_card['language'] == 'xx' else []
    for card in cards:
        if len(textless) >= TEXTLESS_PER_TITLE:
            break
        if card['language'] != 'xx' or card['path'] == main_path or not card['path'].endswith('.jpg') or card['width'] < 1920:
            continue
        file, _ = tmdb_image('original', card['path'], f'{kind}-{slug}-textless-{card["path"][1:-4]}.jpg', provenance)
        textless.append(file)
    return backdrop_file, size, textless


def logo(kind, slug, source, logo_path, provenance):
    if not logo_path or not logo_path.endswith('.png'):
        return None
    file, _ = tmdb_image('original', logo_path, f'{kind}-{slug}-logo-original.png', provenance)
    return file


def portraits(cast, provenance):
    for person in cast:
        if person.get('profilePath'):
            person['profileFile'], _ = tmdb_image('h632', person['profilePath'], f'person-{person["id"]}-h632.jpg', provenance)


def page_urls(provenance):
    return [url for url in provenance if url.startswith('https://www.themoviedb.org/')]


def enrich_movie(item, log):
    ident = item['tmdbId']
    base = next(url for url in item['provenance'] if re.match(r'https://www\.themoviedb\.org/movie/\d+', url)).split('?')[0]
    source = page(base, f'movie-{ident}')
    backdrop_source = page(base + '/images/backdrops', f'movie-{ident}-backdrops')
    data = linked_data(source)
    provenance = [base, base + '/images/backdrops', base + '/images/logos']
    item['tagline'] = tagline(source)
    item['releaseDate'] = us_release(source) or item.get('releaseDate')
    item['voteAverage'], item['voteCount'] = score(data)
    item['crew'] = crew(source)
    item['posterFile'], _ = tmdb_image('original', item['posterPath'], f'movie-{ident}-poster-original.jpg', provenance)
    item['backdropFile'], size, item['textlessBackdropFiles'] = backdrops('movie', ident, ident, backdrop_source, item['backdropPath'], provenance)
    item['logoFile'] = logo('movie', ident, None, item.get('logoPath'), provenance) or item.get('logoFile')
    portraits(item.get('cast', []), provenance)
    item['provenance'] = provenance
    log(f"movie {item['title']}: backdrop {size[0]}x{size[1]}, textless {len(item['textlessBackdropFiles'])}, "
        f"score {item['voteAverage']}, crew {len(item['crew'])}, tagline {bool(item['tagline'])}")


def enrich_show(item, plan, log, dump):
    ident = item['tmdbId']
    base = item['sourceUrls'][0].split('?')[0]
    slug = re.sub(r'[^a-z0-9]+', '-', item['title'].lower().replace('ō', 'o')).strip('-')
    source = page(base + '?language=en-US', f'tv-{ident}')
    backdrop_source = page(base + '/images/backdrops', f'tv-{ident}-backdrops')
    data = linked_data(source)
    provenance = [base + '?language=en-US', base + '/images/backdrops', base + '/images/logos?language=en-US&image_language=en']
    item['tagline'] = tagline(source)
    item['firstAirDate'] = iso_date(data.get('startDate')) or item.get('firstAirDate')
    item['status'] = facts_value(source, 'Status')
    item['voteAverage'], item['voteCount'] = score(data)
    item['crew'] = crew(source)
    item['posterFile'], _ = tmdb_image('original', item['posterPath'], f'tv-{slug}-poster-original.jpg', provenance)
    item['backdropFile'], size, item['textlessBackdropFiles'] = backdrops('tv', ident, slug, backdrop_source, item['backdropPath'], provenance)
    item['logoFile'] = logo('tv', slug, None, item.get('logoPath'), provenance) or item.get('logoFile')
    portraits(item.get('cast', []), provenance)

    wanted = {(entry['season'], entry['episode']) for entry in plan if entry['tmdbId'] == ident}
    season_numbers = sorted({1} | {season for season, _ in wanted})
    seasons = []
    for number in season_numbers:
        url = f'{base}/season/{number}?language=en-US'
        listed = episodes(page(url, f'tv-{ident}-season-{number}'))
        provenance.append(url)
        if not listed:
            raise RuntimeError(f'{item["title"]} season {number}: no episodes found')
        entries = []
        for episode in listed:
            entry = {'episodeNumber': episode['episodeNumber'], 'title': episode['title'], 'airDate': episode['airDate'],
                     'runtimeMinutes': episode['runtimeMinutes']}
            if (number, episode['episodeNumber']) in wanted:
                if episode['stillPath']:
                    entry['stillFile'], _ = tmdb_image('original', episode['stillPath'],
                                                       f'tv-{slug}-s{number:02d}e{episode["episodeNumber"]:02d}-still.jpg', provenance)
                entry['overview'] = EPISODE_OVERVIEWS.get((ident, number, episode['episodeNumber']))
                if dump is not None:
                    dump.append({'show': item['title'], 'tmdbId': ident, 'season': number, 'episode': episode['episodeNumber'],
                                 'title': episode['title'], 'tmdbOverview': episode['tmdbOverview']})
            entries.append(entry)
        seasons.append({'seasonNumber': number, 'name': f'Season {number}', 'airDate': entries[0]['airDate'], 'episodes': entries})
    missing = wanted - {(season['seasonNumber'], entry['episodeNumber']) for season in seasons for entry in season['episodes']}
    if missing:
        raise RuntimeError(f'{item["title"]}: TMDB lists no episode {sorted(missing)}')
    item['seasons'] = seasons

    item['lastAirDate'] = iso_date(data.get('endDate'))
    if not item['lastAirDate'] and item['status'] in ('Ended', 'Canceled'):
        final = last_season_number(source)
        if final:
            url = f'{base}/season/{final}?language=en-US'
            dates = [entry['airDate'] for entry in episodes(page(url, f'tv-{ident}-season-{final}')) if entry['airDate']]
            provenance.append(url)
            item['lastAirDate'] = max(dates) if dates else None
    for legacy in ('seasonNumber', 'episodeNumber', 'episodeTitle'):
        item.pop(legacy, None)
    item['sourceUrls'] = provenance
    log(f"show {item['title']}: backdrop {size[0]}x{size[1]}, textless {len(item['textlessBackdropFiles'])}, "
        f"score {item['voteAverage']}, {item['status']}, seasons {season_numbers}, last air {item['lastAirDate']}")


# ---------------------------------------------------------------------------------------------------------------------
# Provenance and pruning
# ---------------------------------------------------------------------------------------------------------------------
def provenance_markdown(title, intro, items, key):
    lines = [f'# {title}', '', intro, '']
    for item in items:
        year = item.get('year') or ''
        lines += [f"## {item['title']} ({year})", ''] + [f'- {url}' for url in item[key]] + ['']
    return '\n'.join(lines)


def referenced(movies, shows, music):
    files = set()
    for item in movies + shows:
        for key in ('posterFile', 'backdropFile', 'logoFile'):
            if item.get(key):
                files.add(item[key])
        files.update(item.get('textlessBackdropFiles') or [])
        files.update(person['profileFile'] for person in item.get('cast', []) + item.get('crew', []) if person.get('profileFile'))
        for season in item.get('seasons') or []:
            files.update(entry['stillFile'] for entry in season['episodes'] if entry.get('stillFile'))
    files.update(album['coverFile'] for album in music if album.get('coverFile'))
    return {pathlib.PurePosixPath(file).name for file in files}


def main():
    prune = '--prune' in sys.argv
    dump_path = sys.argv[sys.argv.index('--dump-overviews') + 1] if '--dump-overviews' in sys.argv else None
    fixtures = ROOT / 'fixtures'
    movies = json.loads((fixtures / 'movies.json').read_text())
    shows = json.loads((fixtures / 'tv.json').read_text())
    music = json.loads((fixtures / 'music.json').read_text())
    plan = json.loads((ROOT / 'media-plan.json').read_text())['episodes']
    dump = [] if dump_path else None
    log = lambda line: print(line, flush=True)
    for item in movies:
        enrich_movie(item, log)
        (fixtures / 'movies.json').write_text(json.dumps(movies, indent=2, ensure_ascii=False) + '\n')
    for item in shows:
        enrich_show(item, plan, log, dump)
        (fixtures / 'tv.json').write_text(json.dumps(shows, indent=2, ensure_ascii=False) + '\n')
    if dump is not None:
        pathlib.Path(dump_path).write_text(json.dumps(dump, indent=1, ensure_ascii=False) + '\n')

    (fixtures / 'movies-provenance.md').write_text(provenance_markdown(
        'Movie demo provenance',
        'These fixtures use real film metadata and official TMDB-hosted artwork. Playback media is generated separately '
        'and contains no film footage.\n\nThe base list (titles, years, runtimes, US ratings, genres, cast, trailers, '
        'original paraphrased overviews) was retrieved on October 27, 2026 by `fixtures/source-movies.py`. Taglines, US '
        f'release dates, TMDB user scores, directors and writers, and the artwork below were added on {RETRIEVED} by '
        '`fixtures/source-tmdb.py`: posters, backdrops and title logos at TMDB\'s `original` size, up to three backdrops '
        'TMDB lists as "No Language" (no burned-in title), and h632 cast portraits. Both helpers read public canonical TMDB '
        'pages and official image CDN paths at no more than one request every 1.1 seconds, honouring Retry-After for '
        '429/503. Title logos are transparent PNGs from the English-language TMDB logo gallery.', movies, 'provenance'))
    (fixtures / 'tv-provenance.md').write_text(provenance_markdown(
        'TV demo provenance',
        'These fixtures use real series metadata and official TMDB-hosted artwork. Episode files are generated separately '
        'and contain no footage.\n\nThe base list (titles, years, US ratings, genres, cast, trailers, original paraphrased '
        f'overviews) was retrieved on October 27, 2026. On {RETRIEVED} `fixtures/source-tmdb.py` added taglines, first and '
        'last air dates, status, TMDB user scores, creators, season and episode lists (titles, air dates, runtimes), '
        'original-size stills for the episodes the demo plays, posters, backdrops and title logos at TMDB\'s `original` '
        'size, up to three "No Language" backdrops, and h632 cast portraits. Episode overviews are brief original '
        'paraphrases. Requests are paced at no more than one every 1.1 seconds and honour Retry-After for 429/503.',
        shows, 'sourceUrls'))

    if prune:
        keep = referenced(movies, shows, music)
        removed = [path for path in ARTWORK.iterdir()
                   if path.is_file() and re.match(r'(movie|tv|person)-', path.name) and path.name not in keep]
        for path in removed:
            path.unlink()
        log(f'pruned {len(removed)} unreferenced artwork files')
    log(f'done: {requests} requests')


if __name__ == '__main__':
    main()
