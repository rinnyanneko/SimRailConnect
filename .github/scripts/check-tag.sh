#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright (c) 2026 rinnyanneko
#
# check-tag.sh <tag>: decides whether a tag may be released and prints version=... and prerelease=... for GitHub.
# v1.2.3 has to be on main; v1.2.3-beta.1 may also be on dev. Needs the full history (fetch-depth: 0).
set -euo pipefail

tag=$1
fail() { echo "::error title=Not released::$1" >&2; exit 1; }

number='(0|[1-9][0-9]*)'
[[ $tag =~ ^v$number\.$number\.$number(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$ ]] ||
  fail "'$tag' is not a version like v1.2.3 or v1.2.3-beta.1."

if [[ $tag == *-* ]]; then prerelease=true branches=(main dev); else prerelease=false branches=(main); fi
for branch in "${branches[@]}"; do
  if git merge-base --is-ancestor "$tag^{commit}" "origin/$branch" 2> /dev/null; then
    echo "version=${tag#v}"
    echo "prerelease=$prerelease"
    exit 0
  fi
done
where=${branches[*]}
fail "'$tag' is not on ${where/ / or }. Merge it there first."
