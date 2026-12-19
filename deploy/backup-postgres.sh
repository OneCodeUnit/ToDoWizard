#!/bin/sh
set -eu
umask 077

if [ "$#" -ne 1 ]; then
    printf 'Usage: PGDATABASE=database sh %s /path/to/backup.dump\n' "$0" >&2
    exit 2
fi
: "${PGDATABASE:?Set PGDATABASE to the ToDoWizard database}"

archive=$1
case "$archive" in /*) ;; *) archive="./$archive" ;; esac
if [ -e "$archive" ] || [ -L "$archive" ]; then
    printf 'Backup already exists: %s\n' "$archive" >&2
    exit 1
fi

partial=$(mktemp "$archive.partial.XXXXXX")
trap 'rm -f -- "$partial"' EXIT
trap 'exit 1' HUP INT TERM
pg_dump --no-password --format=custom --file="$partial"
pg_restore --list "$partial" >/dev/null
ln -- "$partial" "$archive"
