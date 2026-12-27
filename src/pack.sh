#!/bin/bash
# Makes every package of a release: src/pack.sh <folder>
# One project after the other: the libraries make their package when they are built.
set -euo pipefail
out=$(mkdir -p "$1" && cd "$1" && pwd)
cd "$(dirname "$0")"
for project in BIT.Data.Sync BIT.Data.Sync.AspNetCore BIT.Data.Sync.Console \
  EntityFrameworkCore/BIT.Data.Sync.EfCore EntityFrameworkCore/BIT.Data.Sync.EfCore.Sqlite EntityFrameworkCore/BIT.Data.Sync.EfCore.SqlServer \
  EntityFrameworkCore/NBIT.Data.Sync.EfCore.Npgsql EntityFrameworkCore/BIT.Data.Sync.EfCore.MySql; do
  rm -f "$project"/bin/Release/*.nupkg
  dotnet build "$project" -c Release -v quiet
  cp "$project"/bin/Release/*.nupkg "$out"
done
dotnet pack Tools/SyncFramework.Dashboard -c Release -o "$out" -v quiet
ls -l "$out"
test "$(ls "$out"/*.nupkg | wc -l)" = 9
