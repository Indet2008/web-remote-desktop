import base64, hashlib, os, re, subprocess, sys
from pathlib import Path

root = Path(__file__).resolve().parent.parent
version = re.search(r"<Version>([\d.]+)</Version>", (root / "Remote.csproj").read_text()).group(1)
sha = hashlib.sha256((root / "publish/Remote.exe").read_bytes()).hexdigest()
data = f"Remote\n{version}\n{sha}".encode()
sig = subprocess.run(["openssl", "dgst", "-sha256", "-sign", os.environ.get("REMOTE_SIGN_KEY") or str(root / "secrets/update_sign.pem")], input=data, capture_output=True, check=True).stdout
notes = Path(sys.argv[1])
text = re.sub(r"\s*<!--\s*remote-signature:.*?-->\s*", "\n", notes.read_text()).rstrip()
notes.write_text(f"{text}\n\n<!-- remote-signature: {base64.b64encode(sig).decode()} -->\n")
print(version, sha)
