#!/bin/sh
# Installed beside Keysharp as Keysharp.exe for AutoHotkey editor extensions.
# vscode-autohotkey-debug lowercases environment names. Restore missing uppercase
# names so Keysharp can find its display, home directory and search path.

self=$0
case $self in
  */*) ;;
  *) self=./$self ;;
esac
while [ -L "$self" ]; do
  target=$(readlink "$self")
  case $target in
    /*) self=$target ;;
    *) self=${self%/*}/$target ;;
  esac
done

# Check the inherited environment: the shell may set an unexported HOME itself.
eval "$(awk -v q="'" 'BEGIN {
  if ("HOME" in ENVIRON || !("home" in ENVIRON))
    exit
  for (name in ENVIRON) {
    upper = toupper(name)
    if (upper in ENVIRON || name !~ /^[a-z_][a-z0-9_]*$/)
      continue
    count = split(ENVIRON[name], parts, q)
    value = parts[1]
    for (i = 2; i <= count; i++)
      value = value q "\\" q q parts[i]
    # A shell which holds the name read-only, as bash does UID, would exit on a plain export.
    printf "command export %s=%s%s%s 2>/dev/null\n", upper, q, value, q
  }
}')"

exec "${self%/*}/Keysharp" "$@"
