#!/usr/bin/env bash
# Packaging functions run against a fake publish tree; all system paths are redirected.
# shellcheck disable=SC2034,SC2154,SC2317
set -euo pipefail

REPOSITORY_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
PACKAGER="${REPOSITORY_ROOT}/Keysharp.Install/package-linux.sh"
temporary="$(mktemp -d)"
[[ "${temporary}" == /* && "${temporary}" != / && -d "${temporary}" ]] \
  || { echo 'Expected an absolute temporary directory below the filesystem root.' >&2; exit 1; }
trap 'rm -rf -- "${temporary}"' EXIT HUP INT TERM

fail() {
  echo "archive-lifecycle: $*" >&2
  exit 1
}

assert_absent() {
  [[ ! -e "$1" && ! -L "$1" ]] || fail "unexpected remaining path: $1"
}

assert_same() {
  cmp -s "$1" "$2" || fail "files differ: $1 and $2"
}

assert_license_link() {
  local path="$1" target="$2"
  [[ -L "${path}" && "$(readlink -- "${path}")" == "${target}" ]] \
    || fail "expected license symlink: ${path} -> ${target}"
  assert_same "${REPOSITORY_ROOT}/license.txt" "${path}"
}

assert_interpreter_shim() {
  local path="$1" output
  [[ -f "${path}" && ! -L "${path}" && -x "${path}" ]] || fail "expected executable interpreter shim: ${path}"
  output="$(env -i HOME=/home PATH="${PATH}" shim_upper=lower "${path}" '/ErrorStdOut' 'script with spaces.ahk' '' 'a"b')"
  [[ "${output}" == $'</ErrorStdOut>\n<script with spaces.ahk>\n<>\n<a"b>\n[][]' ]] \
    || fail "interpreter shim did not preserve arguments: ${path}"
  # vscode-autohotkey-debug starts the interpreter with every variable name in lower case.
  output="$(env -i path="${PATH}" home=/home shim_upper=$'it\'s\n$HOME' shim_kept=lower SHIM_KEPT=upper "${path}" run)"
  [[ "${output}" == $'<run>\n[it\'s\n$HOME][upper]' ]] \
    || fail "interpreter shim did not restore a lower-case environment: ${path}"
  # bash holds UID read-only, and is /bin/sh on some systems.
  output="$(env -i path="${PATH}" home=/home uid=0 shim_upper=kept bash --posix "${path}" run 2>&1)"
  [[ "${output}" == $'<run>\n[kept][]' ]] || fail "interpreter shim stopped at a read-only variable: ${path}"
}

# Exercise the real staging, tarball and Debian layout functions without a build.
sed -n '/^restore() {/,/^case "${mode}" in/p' "${PACKAGER}" | sed '$d' \
  > "${temporary}/package-functions.sh"
(
  ROOT="${REPOSITORY_ROOT}"
  ASSETS_DIR="${ROOT}/Keysharp.Install/linux"
  DIST_DIR="${temporary}/dist"
  PUBLISH_DIR="${DIST_DIR}/publish/linux-x64"
  STAGING_DIR="${DIST_DIR}/staging/linux-x64"
  PKG_NAME=keysharp-linux-x64
  PKG_DIR="${STAGING_DIR}/${PKG_NAME}"
  APP_DIR="${PKG_DIR}/app"
  RID=linux-x64
  ETO_DIR=
  # shellcheck source=/dev/null
  source "${temporary}/package-functions.sh"
  publish() {
    mkdir -p "${PUBLISH_DIR}/Keysharp" "${PUBLISH_DIR}/Keyview"
    printf '#!/bin/sh\nprintf "<%%s>\\n" "$@"\nprintf "[%%s][%%s]\\n" "$SHIM_UPPER" "$SHIM_KEPT"\n' \
      > "${PUBLISH_DIR}/Keysharp/Keysharp"
    printf 'fake viewer\n' > "${PUBLISH_DIR}/Keyview/Keyview"
    printf 'fake compiled dash\n' > "${PUBLISH_DIR}/Keysharp/Keysharp.cks"
    cp "${ROOT}/license.txt" "${PUBLISH_DIR}/Keysharp/license.txt"
  }
  stage
  assert_license_link "${APP_DIR}/license.txt" ../doc/license.txt
  assert_interpreter_shim "${APP_DIR}/Keysharp.exe"
  build_tarball
  assert_same "${ROOT}/README.md" "${PKG_DIR}/doc/README.md"
  assert_same "${ROOT}/license.txt" "${PKG_DIR}/doc/license.txt"
  install_tree "${temporary}/debian"
  assert_same "${ROOT}/README.md" "${temporary}/debian/usr/share/doc/keysharp/README.md"
  assert_same "${ROOT}/license.txt" "${temporary}/debian/usr/share/doc/keysharp/copyright"
  assert_license_link "${temporary}/debian/usr/lib/keysharp/license.txt" ../../share/doc/keysharp/copyright
  assert_interpreter_shim "${temporary}/debian/usr/lib/keysharp/Keysharp.exe"
)
mkdir -p "${temporary}/archive"
tar -xzf "${temporary}/dist/keysharp-linux-x64.tar.gz" -C "${temporary}/archive"
archive="${temporary}/archive/keysharp-linux-x64"
assert_same "${REPOSITORY_ROOT}/README.md" "${archive}/doc/README.md"
assert_same "${REPOSITORY_ROOT}/license.txt" "${archive}/doc/license.txt"
assert_license_link "${archive}/app/license.txt" ../doc/license.txt
assert_interpreter_shim "${archive}/app/Keysharp.exe"

mkdir -p "${temporary}/staging-stubs"
for name in dotnet pkill dpkg-query rpm pacman apt-get dnf yum zypper pkttyagent \
    chown udevadm systemctl ldconfig systemd-tmpfiles update-desktop-database \
    update-mime-database gtk-update-icon-cache; do
  cat > "${temporary}/staging-stubs/${name}" <<'EOF'
#!/usr/bin/env bash
printf '%s %s\n' "${0##*/}" "$*" >> "${COMMAND_LOG}"
exit 99
EOF
done
chmod 0755 "${temporary}/staging-stubs/"*
export COMMAND_LOG="${temporary}/staging-commands.log"
staging_path="${temporary}/staging-stubs:${PATH}"
(
  unset HOME
  PATH="${staging_path}" bash "${archive}/install.sh" --install "${temporary}/arch package"
  cd "${temporary}"
  PATH="${staging_path}" RID=linux-x64 KEYSHARP_DIST_DIR="${temporary}/dist" \
    bash "${PACKAGER}" --install source-package
)
for package in 'arch package' source-package; do
  tree="${temporary}/${package}"
  diff -r "${temporary}/debian" "${tree}" || fail "staging layouts differ: ${package}"
  assert_interpreter_shim "${tree}/usr/lib/keysharp/Keysharp.exe"
  for entry in keysharp keyview; do
    [[ -x "${tree}/usr/bin/${entry}" ]] || fail "broken staged command: ${entry}"
    grep -Fq "Exec=/usr/bin/${entry} %f" "${tree}/usr/share/applications/${entry}.desktop" \
      || fail "desktop entry does not use the final /usr/bin path"
  done
  assert_same "${archive}/70-keysharp-i2c-uaccess.rules" \
    "${tree}/usr/lib/udev/rules.d/70-keysharp-i2c-uaccess.rules"
  assert_absent "${tree}/usr/share/applications/mimeapps.list"
  assert_absent "${tree}/usr/share/doc/keysharp/uninstall.sh"
done
assert_absent "${COMMAND_LOG}"

# Block filesystem mutations as well, so invalid destination checks stay harmless.
for name in install cp ln sed chmod; do
  cp "${temporary}/staging-stubs/dotnet" "${temporary}/staging-stubs/${name}"
done
expect_staging_rejection() {
  local status=0
  PATH="${staging_path}" \
    bash "${archive}/install.sh" "$@" > "${temporary}/rejected.log" 2>&1 || status=$?
  [[ "${status}" -eq 2 ]] || fail "expected argument rejection: $* (status ${status})"
}
expect_staging_rejection --install
expect_staging_rejection --install ''
expect_staging_rejection --install "${temporary}/extra" unexpected
expect_staging_rejection --install /
assert_absent "${COMMAND_LOG}"

mkdir -p "${temporary}/stubs"
cat > "${temporary}/stubs/dotnet" <<'EOF'
#!/usr/bin/env bash
[[ "$*" == --list-runtimes ]] || exit 1
echo 'Microsoft.NETCore.App 10.0.0 [fixture]'
EOF
for name in dpkg-query rpm pacman apt-get dnf yum zypper; do
  printf '#!/usr/bin/env bash\nexit 1\n' > "${temporary}/stubs/${name}"
done
for name in pkill chown udevadm update-desktop-database update-mime-database gtk-update-icon-cache; do
  cat > "${temporary}/stubs/${name}" <<'EOF'
#!/usr/bin/env bash
printf '%s %s\n' "${0##*/}" "$*" >> "${COMMAND_LOG}"
EOF
done
chmod 0755 "${temporary}/stubs/"*
TEST_PATH="${temporary}/stubs:${PATH}"
export TEST_PATH

prepare_case() {
  local name="$1" uid="$2" script
  case_dir="${temporary}/${name}"
  mkdir -p "${case_dir}/payload" "${case_dir}/system" "${case_dir}/home"
  cp -a "${archive}/." "${case_dir}/payload/"
  for script in install.sh uninstall.sh component-notice.sh; do
    sed \
      -e 's|${EUID}|${TEST_EUID}|g' \
      -e 's|^  PATH=.*|  PATH="${TEST_PATH}"|' \
      -e "s|/usr/|${case_dir}/system/usr/|g" \
      -e "s|/etc/|${case_dir}/system/etc/|g" \
      "${archive}/${script}" > "${case_dir}/payload/${script}"
  done
  PREFIX="${case_dir}/custom-prefix"
  HOME="${case_dir}/home"
  XDG_DATA_HOME="${case_dir}/custom-xdg"
  XDG_CACHE_HOME="${case_dir}/custom-cache"
  mkdir -p "${XDG_CACHE_HOME}/Keysharp/compiled"
  printf 'entry\n' > "${XDG_CACHE_HOME}/Keysharp/compiled/entry"
  TEST_EUID="${uid}"
  COMMAND_LOG="${case_dir}/commands.log"
  export PREFIX HOME XDG_DATA_HOME XDG_CACHE_HOME TEST_EUID COMMAND_LOG
  docs="${PREFIX}/share/doc/keysharp"
  rule="${case_dir}/system/etc/udev/rules.d/70-keysharp-i2c-uaccess.rules"
  INSTALL_DEPS=false PATH="${TEST_PATH}" bash "${case_dir}/payload/install.sh" \
    > "${case_dir}/install.log" 2>&1 \
    || { cat "${case_dir}/install.log" >&2; fail "${name}: install failed"; }
  assert_same "${archive}/doc/README.md" "${docs}/README.md"
  assert_same "${archive}/doc/license.txt" "${docs}/license.txt"
  assert_same "${archive}/70-keysharp-i2c-uaccess.rules" "${docs}/70-keysharp-i2c-uaccess.rules"
  [[ -x "${docs}/uninstall.sh" ]] || fail "${name}: installed uninstaller is not executable"
  assert_license_link "${PREFIX}/lib/keysharp/license.txt" ../../share/doc/keysharp/license.txt
  assert_interpreter_shim "${PREFIX}/lib/keysharp/Keysharp.exe"
  assert_absent "${PREFIX}/README.md"
  assert_absent "${PREFIX}/license.txt"
}

uninstall_case() {
  local source="$1"
  PATH="${TEST_PATH}" bash "${source}" > "${case_dir}/uninstall.log" 2>&1 \
    || { cat "${case_dir}/uninstall.log" >&2; fail "uninstall failed: ${source}"; }
  assert_absent "${PREFIX}/lib/keysharp"
  assert_absent "${PREFIX}/bin/keysharp"
  assert_absent "${PREFIX}/bin/keyview"
  local name
  for name in uninstall.sh README.md license.txt 70-keysharp-i2c-uaccess.rules; do
    assert_absent "${docs}/${name}"
  done
}

prepare_case root-installed 0
assert_same "${archive}/70-keysharp-i2c-uaccess.rules" "${rule}"
uninstall_case "${docs}/uninstall.sh"
assert_absent "${rule}"
assert_absent "${docs}"
[[ -f "${XDG_CACHE_HOME}/Keysharp/compiled/entry" ]] || fail "a root uninstall removed a user's cache"
grep -Fq 'udevadm control --reload-rules' "${COMMAND_LOG}" \
  || fail "root lifecycle did not refresh the redirected udev rule"

prepare_case root-modified 0
printf '# local customization\n' >> "${rule}"
cp "${rule}" "${case_dir}/expected.rules"
printf 'unrelated documentation\n' > "${docs}/local-notes.txt"
uninstall_case "${docs}/uninstall.sh"
assert_same "${case_dir}/expected.rules" "${rule}"
[[ "$(cat "${docs}/local-notes.txt")" == 'unrelated documentation' ]] \
  || fail "unrelated documentation was changed"

prepare_case root-symlink 0
mv "${rule}" "${case_dir}/symlink-target.rules"
ln -s "${case_dir}/symlink-target.rules" "${rule}"
[[ -L "${rule}" ]] || fail "native symlinks are required; run this fixture on Linux"
uninstall_case "${docs}/uninstall.sh"
[[ -L "${rule}" ]] || fail "the custom udev symlink was removed"
assert_same "${archive}/70-keysharp-i2c-uaccess.rules" "${case_dir}/symlink-target.rules"
assert_absent "${docs}"

prepare_case root-archive 0
uninstall_case "${case_dir}/payload/uninstall.sh"
assert_absent "${rule}"
assert_absent "${docs}"

prepare_case user-installed 1000
[[ -f "${XDG_DATA_HOME}/applications/keysharp.desktop" ]] \
  || fail "user install ignored XDG_DATA_HOME"
[[ -f "${XDG_DATA_HOME}/mime/packages/keysharp.xml" ]] \
  || fail "user MIME registration ignored XDG_DATA_HOME"
assert_absent "${case_dir}/system/usr/share/applications/keysharp.desktop"
assert_absent "${rule}"
uninstall_case "${docs}/uninstall.sh"
assert_absent "${docs}"
assert_absent "${XDG_DATA_HOME}/applications/keysharp.desktop"
assert_absent "${XDG_DATA_HOME}/mime/packages/keysharp.xml"
assert_absent "${XDG_CACHE_HOME}/Keysharp"

# A cache the user cannot remove is kept with a note, and the cleanup after it still runs. Permissions do not bind root.
if [[ "$(id -u)" -ne 0 ]]; then
  prepare_case user-unremovable-cache 1000
  chmod 0555 "${XDG_CACHE_HOME}/Keysharp/compiled"
  : > "${COMMAND_LOG}"
  status=0
  PATH="${TEST_PATH}" bash "${docs}/uninstall.sh" > "${case_dir}/uninstall.log" 2>&1 || status=$?
  chmod 0755 "${XDG_CACHE_HOME}/Keysharp/compiled"
  [[ "${status}" -eq 0 ]] || { cat "${case_dir}/uninstall.log" >&2; fail "uninstall failed on a cache it cannot remove"; }
  [[ -f "${XDG_CACHE_HOME}/Keysharp/compiled/entry" ]] || fail "the unremovable cache was not kept"
  grep -Fq "Kept the Keysharp cache at ${XDG_CACHE_HOME}/Keysharp" "${case_dir}/uninstall.log" \
    || fail "the kept cache was not reported"
  assert_absent "${PREFIX}/lib/keysharp"
  assert_absent "${XDG_DATA_HOME}/applications/keysharp.desktop"
  for name in update-desktop-database update-mime-database gtk-update-icon-cache; do
    grep -Fq "${name} " "${COMMAND_LOG}" || fail "cleanup after the kept cache did not run: ${name}"
  done
fi

echo 'Keysharp archive lifecycle checks passed.'
