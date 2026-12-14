#!/bin/sh
# Dev only: creates tiny dummy video files (2 s black) for well-known titles so Emby fetches real artwork.
# Run from the repo root while the emby-dev container is up; existing files are left alone.
set -eu

MOVIES="The Matrix (1999)|Inception (2010)|Blade Runner 2049 (2017)|Interstellar (2014)|The Dark Knight (2008)|\
Dune (2021)|Arrival (2016)|Mad Max Fury Road (2015)|Parasite (2019)|Spirited Away (2001)|Alien (1979)|\
Pulp Fiction (1994)|The Godfather (1972)|Amelie (2001)|Everything Everywhere All at Once (2022)|\
Oppenheimer (2023)|The Grand Budapest Hotel (2014)|Toy Story (1995)|Gladiator (2000)|Her (2013)"

# "Series|seasons|episodes per season"
SERIES="Breaking Bad|2|3
The Expanse|2|3
The Office (US)|2|3
Stranger Things|2|2
Severance|1|3
The Mandalorian|1|3
Chernobyl|1|3
Planet Earth II|1|3"

docker exec emby-dev sh -c '[ -f /tmp/dummy.mkv ] || /bin/ffmpeg -v error -y -f lavfi -i color=black:s=320x180:d=2 /tmp/dummy.mkv'

echo "$MOVIES" | tr '|' '\n' | while read -r m; do
  docker exec emby-dev sh -c 'd="/media/movies/$1"; mkdir -p "$d"; [ -f "$d/$1.mkv" ] || cp /tmp/dummy.mkv "$d/$1.mkv"' _ "$m"
done

echo "$SERIES" | while IFS='|' read -r name seasons episodes; do
  s=1
  while [ "$s" -le "$seasons" ]; do
    e=1
    while [ "$e" -le "$episodes" ]; do
      f=$(printf '%s S%02dE%02d.mkv' "$name" "$s" "$e")
      dir=$(printf '/media/tv/%s/Season %02d' "$name" "$s")
      docker exec emby-dev sh -c 'mkdir -p "$1"; [ -f "$1/$2" ] || cp /tmp/dummy.mkv "$1/$2"' _ "$dir" "$f"
      e=$((e + 1))
    done
    s=$((s + 1))
  done
done

echo "Movies: $(docker exec emby-dev sh -c 'ls /media/movies | wc -l'), episodes: $(docker exec emby-dev sh -c 'find /media/tv -name "*.mkv" | wc -l')"
