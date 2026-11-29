#!/usr/bin/env bash
# Generates the synthetic playback test-media matrix (promoted from an earlier playback prototype's
# gen-media.sh) into an output directory laid out as a media-server library:
#
#   <out>/Movies/...   feature-length-ish edge cases (A–I and J–K below)
#   <out>/TV/...       two shows × two seasons × three episodes, incl. a multi-episode file (S01E01-E02)
#   <out>/Music/...    FLAC, ALAC, MP3, AAC, Opus, AIFF and a compilation album
#
# Usage:  e2e/generate-playback-media.sh <out-dir>
#   FFMPEG=/path/to/ffmpeg   use a specific ffmpeg (default: $FFMPEG_PATH, else ffmpeg on PATH); needs libx264,
#                            libx265, aac, ac3, eac3, flac, alac, libmp3lame and libopus.
#   ONLY="A B music"         generate only these groups (A B C D E F G H I J K tv music); default: all.
#
# Idempotent: every output is written to a ".partial" file and renamed when ffmpeg succeeds, and an existing output is
# skipped, so an interrupted run resumes and a second run does nothing. Everything is synthetic (lavfi test sources,
# sine tones, made-up titles); nothing is downloaded. Full run ≈ 300 MB and a few minutes (B's 4K HEVC dominates).
set -euo pipefail

OUT=${1:?usage: generate-playback-media.sh <out-dir>}
FF=${FFMPEG:-${FFMPEG_PATH:-ffmpeg}}
ONLY=${ONLY:-}
R=24000/1001
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)
WORK="$OUT/.work"
mkdir -p "$WORK"

want() { [ -z "$ONLY" ] || case " $ONLY " in *" $1 "*) return 0 ;; *) return 1 ;; esac; }
ff() { "$FF" -hide_banner -nostdin -loglevel error -y "$@"; }

# gen <target> <ffmpeg args without the output>: writes <target> atomically, skips it when it already exists.
gen() {
  local target=$1; shift
  if [ -s "$target" ]; then echo "  skip   ${target#$OUT/}"; return 0; fi
  mkdir -p "$(dirname "$target")"
  local ext=${target##*.}
  local partial="${target%.*}.partial.$ext"
  rm -f "$partial"
  ff "$@" "$partial"
  mv -f "$partial" "$target"
  echo "  wrote  ${target#$OUT/}"
}

# Scratch helper: like gen, but under .work (intermediate files are reused by later steps).
work() { gen "$WORK/$1" "${@:2}"; }

# ---- subtitles: a cue every 5 s whose text names its own start time ---------------
srt_time() { awk -v s="$1" 'BEGIN { h = int(s / 3600); m = int(s / 60) % 60; x = s - h * 3600 - m * 60; printf "%02d:%02d:%06.3f", h, m, x }' | tr . ,; }
ass_time() { awk -v s="$1" 'BEGIN { h = int(s / 3600); m = int(s / 60) % 60; x = s - h * 3600 - m * 60; printf "%d:%02d:%05.2f", h, m, x }'; }
write_subs() {   # write_subs <srt> <ass> <seconds> <label>
  local srt=$1 ass=$2 duration=$3 label=$4 i=0 s=1
  [ -s "$srt" ] && [ -s "$ass" ] && return 0
  : > "$srt.partial"
  {
    printf '[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n'
    printf 'Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n'
    printf 'Style: Default,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,40,1\n'
    printf 'Style: Sign,Arial,48,&H0000FFFF,&H000000FF,&H00000000,&H64000000,1,0,0,0,100,100,0,0,1,2,0,8,10,10,40,1\n\n'
    printf '[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n'
  } > "$ass.partial"
  while [ "$s" -lt $((duration - 2)) ]; do
    i=$((i + 1))
    local e; e=$(awk -v s="$s" 'BEGIN { print s + 3.5 }')
    printf '%d\n%s --> %s\n%s cue %d @ %ss\n<i>second line</i>\n\n' "$i" "$(srt_time "$s")" "$(srt_time "$e")" "$label" "$i" "$s" >> "$srt.partial"
    printf 'Dialogue: 0,%s,%s,Default,,0,0,0,,{\\b1}ASS cue %d{\\b0} @ %ss\\Nline two\n' "$(ass_time "$s")" "$(ass_time "$e")" "$i" "$s" >> "$ass.partial"
    if [ $(((i - 1) % 4)) -eq 0 ]; then
      printf 'Dialogue: 1,%s,%s,Sign,,0,0,0,,{\\pos(960,100)}SIGN %d\n' "$(ass_time "$s")" "$(ass_time $((s + 2)))" "$i" >> "$ass.partial"
    fi
    s=$((s + 5))
  done
  mv -f "$srt.partial" "$srt"; mv -f "$ass.partial" "$ass"
}

# ffmetadata chapters: chapters <file> <title:start:end>...  (seconds)
chapters() {
  local file=$1; shift
  { echo ';FFMETADATA1'
    for c in "$@"; do
      IFS=: read -r title start end <<< "$c"
      printf '[CHAPTER]\nTIMEBASE=1/1000\nSTART=%d\nEND=%d\ntitle=%s\n' $((start * 1000)) $((end * 1000)) "$title"
    done; } > "$file"
}

# A tiny PGS (.sup) with four bitmap events (2–5 s, 8–12 s, 15–18 s, 24–27 s) — ffmpeg cannot render text to a
# bitmap subtitle, so this was generated once by a small PGS encoder script (gzip + base64; 8780 bytes decoded).
PGS_SUP_GZ_B64='H4sIAAAAAAACA+2YoU7DQBzG/72t6zZMCe1A1uDnQGGxewgeAIGaOkH2AGRmlqfAMSaQBIPkCUhQoCAZ17svNHehgFqy9pu4tb/v
f6ea/r50cirqthDzG8leorvHqYgWiUqidOdy8p3vyzCySGk5q3Amu2ZNtZboReu1MlfrKs3jJ7MuJX4od8lKK3P7+zpTsrqIyr+t
ur6OZG7ICQkJCcnPZCveZv94S1dveG1ves+PziE7ziHWHxUP3QHs9g4/tecfFfgHeXgGcI1/kObJkfVPMm6Hf+buiRuRk5OTk2+a
N8jwcKizdDpdeobvwPDgoZ2B3d5sce4ZvhsYHnl4BnCN4ZHm/YU1fP+qTYZ3690rU6ZMmTJl2py0QR0KLcX1oIObwutQMToUeNh/
gN3e4t3/StILOhTy8Azgmg6FNB982A41eGtfh8LTd88ZznCGM5zhDGc48/dMg1oqeqBrmofZ2GupCVoqeNgwgc3eL8oVeS1MIgAA'

echo "Playback media matrix -> $OUT (ffmpeg: $FF)"

# ---- A: 3 min 1080p H.264, irregular GOPs (6 shots of uneven length + scenecut + keyint 250 + forced keyframes),
#         AAC 2.0 eng + AC-3 5.1 spa, SRT + ASS, chapters Intro/Credits — the Direct Stream / transcode work horse ----------
if want A; then
  A="$OUT/Movies/Alpha Irregular (2024)/Alpha Irregular (2024).mkv"
  A_KF=5.078,7.922,12.590,20.593,26.234,30.803,37.927,45.392,60.382,62.554,64.604,72.650,85.186,96.474,102.127,109.657,116.329,122.488,135.960,140.280,142.409,149.702,163.913,175.021
  work A_video.mkv \
    -f lavfi -i "testsrc2=s=1920x1080:r=$R:d=37" -f lavfi -i "smptehdbars=s=1920x1080:r=$R:d=11" \
    -f lavfi -i "testsrc=s=1920x1080:r=$R:d=52" -f lavfi -i "rgbtestsrc=s=1920x1080:r=$R:d=7" \
    -f lavfi -i "testsrc2=s=1920x1080:r=$R:d=43,negate" -f lavfi -i "yuvtestsrc=s=1920x1080:r=$R:d=30" \
    -filter_complex "[0][1][2][3][4][5]concat=n=6:v=1:a=0,format=yuv420p[v]" -map "[v]" \
    -c:v libx264 -preset veryfast -crf 20 -x264-params keyint=250:min-keyint=24:scenecut=40 -force_key_frames "$A_KF" -f matroska
  work A_eng.m4a -f lavfi -i "sine=f=440:r=48000:d=180,volume=0.3" -f lavfi -i "sine=f=1000:r=48000:d=180:b=4,volume=0.3" \
    -filter_complex "[0][1]amix=2[a]" -map "[a]" -ac 2 -c:a aac -b:a 160k
  work A_spa.ac3 -f lavfi -i "sine=f=660:r=48000:d=180" -filter_complex "[0]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[a]" -map "[a]" -c:a ac3 -b:a 384k
  write_subs "$WORK/A_eng.srt" "$WORK/A_eng.ass" 180 "SRT"
  chapters "$WORK/A_chapters.txt" "Intro:0:30" "Main:30:170" "Credits:170:180"
  gen "$A" -i "$WORK/A_video.mkv" -i "$WORK/A_eng.m4a" -i "$WORK/A_spa.ac3" -i "$WORK/A_eng.srt" -i "$WORK/A_eng.ass" -f ffmetadata -i "$WORK/A_chapters.txt" \
    -map 0:v -map 1:a -map 2:a -map 3:s -map 4:s -map_chapters 5 -c copy \
    -metadata:s:a:0 language=eng -metadata:s:a:0 title="English Stereo" -metadata:s:a:1 language=spa -metadata:s:a:1 title="Spanish 5.1" \
    -metadata:s:s:0 language=eng -metadata:s:s:0 title="English SRT" -metadata:s:s:1 language=eng -metadata:s:s:1 title="English ASS" \
    -disposition:a:0 default
  # Scanner-recorded sidecar next to A (Name.lang[.forced].srt).
  [ -s "${A%.mkv}.spa.forced.srt" ] || cp "$WORK/A_eng.srt" "${A%.mkv}.spa.forced.srt"
fi

# ---- B: 30 s 2160p HEVC Main10 HDR10 (PQ/BT.2020, mastering display + MaxCLL in the MKV Colour element), x265 default
#         open GOP (CRA + RASL), E-AC-3 5.1. Two passes so matroska writes container HDR metadata like a real remux. -----
if want B; then
  X="hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:log-level=error"
  work B_pass1.mkv -f lavfi -i "testsrc2=s=3840x2160:r=$R:d=30" \
    -vf "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv" \
    -c:v libx265 -preset ultrafast -x265-params "$X:keyint=24"
  gen "$OUT/Movies/Bravo HDR (2024)/Bravo HDR (2024).mkv" -i "$WORK/B_pass1.mkv" -f lavfi -i "sine=f=550:r=48000:d=30" \
    -filter_complex "[1]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[a]" -map 0:v -map "[a]" \
    -c:v libx265 -preset ultrafast -profile:v main10 -x265-params "$X:keyint=120:min-keyint=24" \
    -c:a eac3 -b:a 448k -metadata:s:a:0 language=eng
fi

# ---- C: 1 min MP4 H.264/AAC, faststart — Direct Play --------------------------------------------------------------------
if want C; then
  gen "$OUT/Movies/Charlie Direct (2024)/Charlie Direct (2024).mp4" \
    -f lavfi -i "testsrc2=s=1280x720:r=30:d=60" -f lavfi -i "sine=f=440:r=48000:d=60" \
    -c:v libx264 -preset veryfast -crf 23 -g 60 -ac 2 -c:a aac -b:a 128k -metadata:s:a:0 language=eng -movflags +faststart
fi

# ---- D: MP4 with an edit list — the video starts at t = 1.4 s (B-frames + an empty edit), the timeline-gate file ----------
if want D; then
  work D_base.mp4 -f lavfi -i "testsrc2=s=1280x720:r=30:d=40" -f lavfi -i "sine=f=500:r=48000:d=40" \
    -c:v libx264 -preset veryfast -crf 23 -g 30 -bf 2 -ac 2 -c:a aac -b:a 128k
  gen "$OUT/Movies/Delta Offset (2024)/Delta Offset (2024).mp4" -i "$WORK/D_base.mp4" -map 0 -c copy -output_ts_offset 1.4 -movflags +faststart
fi

# ---- E: 1080p HEVC 8-bit SDR with x265's default open GOP + AAC — the SDR open-GOP case (Original + rung in one ladder) --
if want E; then
  gen "$OUT/Movies/Echo Open GOP (2024)/Echo Open GOP (2024).mkv" \
    -f lavfi -i "testsrc2=s=1920x1080:r=$R:d=45" -f lavfi -i "sine=f=350:r=48000:d=45" \
    -c:v libx265 -preset ultrafast -x265-params "keyint=96:min-keyint=24:log-level=error" -pix_fmt yuv420p -ac 2 \
    -c:a aac -b:a 160k -metadata:s:a:0 language=eng
fi

# ---- F: variable frame rate (24 → 30 → 24 fps sections) in MKV ---------------------------------------------------------
if want F; then
  gen "$OUT/Movies/Foxtrot Variable (2024)/Foxtrot Variable (2024).mkv" \
    -f lavfi -i "testsrc2=s=1280x720:r=24:d=12" -f lavfi -i "testsrc=s=1280x720:r=30:d=12" -f lavfi -i "testsrc2=s=1280x720:r=24:d=12" \
    -f lavfi -i "sine=f=420:r=48000:d=36" \
    -filter_complex "[0][1][2]concat=n=3:v=1:a=0,format=yuv420p[v]" -map "[v]" -map 3:a -fps_mode vfr -ac 2 \
    -c:v libx264 -preset veryfast -crf 23 -g 48 -c:a aac -b:a 128k
fi

# ---- G: high frame rate (119.88 fps) 1080p H.264 in MP4 — the "> 60 fps" cap --------------------------------------------
if want G; then
  gen "$OUT/Movies/Golf High Rate (2024)/Golf High Rate (2024).mp4" \
    -f lavfi -i "testsrc2=s=1920x1080:r=120000/1001:d=20" -f lavfi -i "sine=f=600:r=48000:d=20" \
    -c:v libx264 -preset veryfast -crf 23 -g 240 -ac 2 -c:a aac -b:a 128k
fi

# ---- H: anamorphic NTSC widescreen (720×480, SAR 32:27 → 16:9) H.264 + AC-3 2.0 in MKV ----------------------------------
if want H; then
  gen "$OUT/Movies/Hotel Anamorphic (2024)/Hotel Anamorphic (2024).mkv" \
    -f lavfi -i "testsrc2=s=720x480:r=30000/1001:d=30,setsar=32/27" -f lavfi -i "sine=f=380:r=48000:d=30" \
    -c:v libx264 -preset veryfast -crf 23 -g 60 -ac 2 -c:a ac3 -b:a 192k -metadata:s:a:0 language=eng
fi

# ---- I: 60 s 1080p H.264 + AAC with a PGS (image) subtitle track and an SRT track — image-subtitle burn-in ------------
if want I; then
  printf '%s' "$PGS_SUP_GZ_B64" | tr -d '\n' | base64 --decode | gunzip > "$WORK/I_events.sup"
  write_subs "$WORK/I_eng.srt" "$WORK/I_eng.ass" 60 "SRT"
  # -copyts: without it ffmpeg moves each input to start at 0, so the .sup's first event (2 s) — and every later one — would
  # land 2 s early (files made without it have the events at 0–3, 6–10, 13–16 and 22–25 s).
  gen "$OUT/Movies/India Image Subtitles (2024)/India Image Subtitles (2024).mkv" -copyts \
    -f lavfi -i "testsrc2=s=1920x1080:r=$R:d=60" -f lavfi -i "sine=f=470:r=48000:d=60" -i "$WORK/I_events.sup" -i "$WORK/I_eng.srt" \
    -map 0:v -map 1:a -map 2:s -map 3:s -c:v libx264 -preset veryfast -crf 23 -g 120 -ac 2 -c:a aac -b:a 128k -c:s copy \
    -metadata:s:a:0 language=eng -metadata:s:s:0 language=eng -metadata:s:s:0 title="English (PGS)" \
    -metadata:s:s:1 language=eng -metadata:s:s:1 title="English"
fi

# ---- J: 20 s 1080p HEVC Main10 HDR10 + AAC whose picture is a PQ grey ramp (10 → 1000 nits) above two flat patches of
#         known level (≈ 10 nits left, ≈ 203 nits reference white right): the tone-map luminance check -------------------------
if want J; then
  JX="hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:keyint=48:log-level=error"
  gen "$OUT/Movies/Juliet Patches HDR (2024)/Juliet Patches HDR (2024).mkv" \
    -f lavfi -i "color=c=black:s=1920x1080:r=$R:d=20,format=yuv420p10le,geq=lum='if(lt(Y,540),321+X*402/1920,if(lt(X,960),321,572))':cb=512:cr=512,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv" \
    -f lavfi -i "sine=f=600:r=48000:d=20" -map 0:v -map 1:a \
    -c:v libx265 -preset ultrafast -profile:v main10 -x265-params "$JX" -ac 2 -c:a aac -b:a 128k -metadata:s:a:0 language=eng
fi

# ---- K: 20 s 1080p HEVC Main10 HLG (ARIB STD-B67, BT.2020) + AAC — HLG passthrough / tone map -----------------------------
if want K; then
  gen "$OUT/Movies/Kilo HLG (2024)/Kilo HLG (2024).mkv" \
    -f lavfi -i "testsrc2=s=1920x1080:r=$R:d=20,format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc:range=tv" \
    -f lavfi -i "sine=f=640:r=48000:d=20" -map 0:v -map 1:a \
    -c:v libx265 -preset ultrafast -profile:v main10 -x265-params "colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc:keyint=48:log-level=error" \
    -ac 2 -c:a aac -b:a 128k -metadata:s:a:0 language=eng
fi

# ---- TV: two shows × two seasons × three episodes (20 s each); S01E01-E02 is one multi-episode file -----------------------
if want tv; then
  for show in 1 2; do
    name="Matrix Show $( [ $show -eq 1 ] && echo One || echo Two )"
    for season in 1 2; do
      for episode in 1 2 3; do
        tag=$(printf 'S%02dE%02d' $season $episode)
        if [ $show -eq 1 ] && [ $season -eq 1 ] && [ $episode -eq 2 ]; then continue; fi   # part of S01E01-E02
        if [ $show -eq 1 ] && [ $season -eq 1 ] && [ $episode -eq 1 ]; then tag="S01E01-E02"; fi
        freq=$((300 + show * 100 + season * 20 + episode * 5))
        gen "$OUT/TV/$name/Season $(printf '%02d' $season)/$name - $tag.mkv" \
          -f lavfi -i "testsrc2=s=1280x720:r=$R:d=20,hue=h=$((show * 90 + season * 30 + episode * 10))" -f lavfi -i "sine=f=$freq:r=48000:d=20" \
          -c:v libx264 -preset veryfast -crf 26 -g 48 -ac 2 -c:a aac -b:a 128k -metadata:s:a:0 language=eng
      done
    done
  done
fi

# ---- Music: one album per codec family plus a compilation (TCMP) ---------------------------------------------------------
if want music; then
  album="$OUT/Music/Matrix Artist/Matrix Formats (2024)"
  # track <n> <title> <frequency> <sample rate> <file extension> <codec args...>
  track() {
    local n=$1 title=$2 freq=$3 rate=$4 ext=$5; shift 5
    gen "$album/0$n - $title.$ext" -f lavfi -i "sine=f=$freq:r=$rate:d=40" \
      -metadata "artist=Matrix Artist" -metadata "album_artist=Matrix Artist" -metadata "album=Matrix Formats" \
      -metadata "date=2024" -metadata "track=$n/6" -metadata "title=$title" "$@"
  }
  track 1 "Lossless Flac"      330 44100 flac -c:a flac -sample_fmt s16
  track 2 "Apple Lossless"     349 48000 m4a  -c:a alac -sample_fmt s32p
  track 3 "Mpeg Layer Three"   370 44100 mp3  -c:a libmp3lame -b:a 192k
  track 4 "Advanced Audio"     392 44100 m4a  -c:a aac -b:a 192k -movflags +faststart
  track 5 "Opus Voice"         415 48000 opus -c:a libopus -b:a 128k
  track 6 "Interchange Format" 440 44100 aiff -c:a pcm_s16be -write_id3v2 1
  comp="$OUT/Music/Various Artists/Matrix Compilation (2023)"
  for n in 1 2 3; do
    gen "$comp/0$n - Compilation Song $n.flac" -f lavfi -i "sine=f=$((500 + n * 40)):r=44100:d=30" \
      -metadata "artist=Matrix Guest $n" -metadata "album_artist=Various Artists" -metadata "album=Matrix Compilation" \
      -metadata "date=2023" -metadata "track=$n/3" -metadata "title=Compilation Song $n" -metadata "compilation=1" -c:a flac
  done
fi

# Intermediate files are kept in .work so a re-run skips them; delete it to reclaim space.
# Library files are backdated so the scanner's "recently modified" stability rule does not hold them back.
find "$OUT" -path "$WORK" -prune -o -type f ! -name '*.partial.*' -exec touch -t 202401010000 {} +
echo "done."
