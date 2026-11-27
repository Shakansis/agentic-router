set -eu
umask 077
root="$HOME/.local/share/agentic-router/searxng"
revision=b5605b8f2fa2591108ab8e3f4fc16e88f7d66fe4
for tool in python3 git flock; do
  command -v "$tool" >/dev/null || { echo "AR_SETUP missing-$tool"; exit 1; }
done
mkdir -p "$root"
exec 9>"$root/install.lock"
flock -x 9
if test -x "$root/v1/venv/bin/python" && test -f "$root/v1/serve.py"; then exit 0; fi
dir=$(mktemp -d "$root/install.XXXXXXXX")
trap 'if test -d "$dir" && ! test -L "$root/v1"; then rm -rf -- "$dir"; fi' EXIT
python3 -m venv "$dir/venv" || { echo "AR_SETUP missing-venv"; exit 1; }
git init -q "$dir/src"
git -C "$dir/src" fetch -q --depth 1 https://github.com/searxng/searxng.git "$revision"
git -C "$dir/src" checkout -q --detach FETCH_HEAD
test "$(git -C "$dir/src" rev-parse HEAD)" = "$revision"
"$dir/venv/bin/pip" --disable-pip-version-check install -q -r "$dir/src/requirements.txt" waitress==3.0.2
cat > "$dir/settings.yml" <<'YAML'
use_default_settings: true
server:
  bind_address: "127.0.0.1"
  limiter: false
search:
  formats: [html, json]
YAML
cat > "$dir/serve.py" <<'AR_PYTHON'
__AR_SEARXNG_SERVER__
AR_PYTHON
ln -s "$dir" "$dir/link"
mv -Tf "$dir/link" "$root/v1"
