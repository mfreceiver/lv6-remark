"""从实际 Linux 框架依赖包验证 CLI 协议、像素、工程回读与拒绝覆盖。"""
import json
import os
import shlex
import shutil
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import zipfile
import zlib


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def exercise(stage, work):
    with zipfile.ZipFile(next(stage.glob("lv6-remark-cli-*-linux-x64.zip"))) as package:
        package.extractall(work)
    host = work / "lv6-remark-cli"
    host.chmod(0o755)
    env = {k: v for k, v in os.environ.items() if k not in ("DISPLAY", "WAYLAND_DISPLAY")}
    if not env.get("DOTNET_ROOT") and (dotnet := shutil.which("dotnet")):
        env["DOTNET_ROOT"] = str(Path(dotnet).resolve().parent)
    original = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">2I5B", 128, 96, 8, 2, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress((b"\0" + b"\xff\0\0\0\0\xff" * 64) * 96)) + chunk(b"IEND", b""))
    source = work / "中文 图.png"
    source.write_bytes(original)

    def run(*args, script="", code=0):
        result = subprocess.run([host, *args], input=script, text=True, encoding="utf-8", cwd=work,
                                env=env, capture_output=True, timeout=60)
        if result.returncode != code:
            raise RuntimeError((args, result.returncode, result.stdout, result.stderr))
        response = json.loads(result.stderr if code else result.stdout)
        assert response["success"] == (code == 0)
        return response

    def help_text(*args):
        result = subprocess.run([host, *args], cwd=work, env=env, capture_output=True, timeout=20)
        assert result.returncode == 0 and not result.stderr, (args, result.stderr)
        return result.stdout.decode("utf-8")

    # Help must work without an input file, a display, external documentation or the font bundle.
    (work / "fonts").rename(work / "fonts-offline")
    (work / "operations.schema.json").rename(work / "schema-offline")
    overview = help_text("--help")
    assert overview == help_text("-h") == help_text("help")
    guide = json.loads(help_text("--help", "--json"))
    version = json.loads(help_text("--version", "--json"))
    assert version["version"] == guide["version"] and version["protocolVersion"] == 1
    assert help_text("-V").strip() == "lv6-remark-cli " + guide["version"]
    schema = json.loads(help_text("--schema"))
    assert schema == guide["schema"] == json.loads((work / "schema-offline").read_text(encoding="utf-8"))
    assert set(guide["commands"]) == set("list restore create apply add update move reorder delete preview export".split())
    assert set(guide["exitCodes"]) == {"0", "1", "2"}
    manual = help_text("--help", "--all")
    for key in guide["commands"]:
        assert key in overview and key in manual
        page = help_text(key, "--help")
        assert page == help_text("help", key) and "--json" in page
    assert "--amount" not in help_text("add", "average", "--help")
    assert "--font-size" in help_text("update", "text", "-h")
    assert "average" in json.loads(help_text("help", "add", "average", "--json"))["annotationTypes"]
    assert set(guide["annotationTypes"]) == set(schema["$defs"]["type"]["enum"])
    assert len(guide["annotationTypes"]) == 13
    for topic in [("unknown",), ("add", "unknown"), ("list", "text")]:
        run("help", *topic, code=2)
    (work / "fonts-offline").rename(work / "fonts")
    (work / "schema-offline").rename(work / "operations.schema.json")
    for key, info in guide["annotationTypes"].items():
        args = shlex.split(info["example"])
        assert args[1:4] == ["add", "input.png", key]
        assert run("add", source, *args[3:], "--dry-run")["annotationCount"] == 1
    assert run("apply", source, "--script", "-", "--dry-run",
               script=json.dumps(guide["scriptExample"]))["annotationCount"] == 1
    literal = run("add", source, "text", "--x", "1", "--y", "2", "--text", "--help", "--dry-run")
    assert literal["annotations"][0]["text"] == "--help"

    script = (work / "examples/operations.json").read_text(encoding="utf-8")
    run("apply", source, "--script", "-", "--dry-run", "-o", "dry.ftif", script=script)
    assert not (work / "dry.ftif").exists()
    result = run("apply", source, "--script", "-", "-o", "new.ftif", "--export", "new.png", script=script)
    identity = result["refs"]["mask"]
    reopened = run("list", "new.ftif")["annotations"]
    assert reopened[-1]["$type"] == "Average" and reopened[-1]["id"] == identity
    run("export", "new.ftif", "-o", "again.png")
    assert (work / "again.png").read_bytes() == (work / "new.png").read_bytes()
    run("move", "new.ftif", "--id", identity, "--dx", "2", "--dy", "1", "-o", "moved.ftif")
    changed = run("update", "moved.ftif", "--id", identity, "--type", "blur", "--amount", "23", "-o", "blur.ftif")
    assert changed["annotations"][-1]["id"] == identity and changed["annotations"][-1]["amount"] == 23
    run("export", "blur.ftif", "-o", "flat.tif")
    run("preview", "blur.ftif", "-o", "tiny.jpg", "--max-size", "30", "--quality", "80")
    number = {"op": "add", "type": "number", "x": 40, "y": 40, "number": 1}
    steps = [dict(number, ref="first"), {"op": "update", "ref": "first", "x": 40}]
    check = run("apply", source, "--script", "-", "--dry-run", script=json.dumps({"version": 1, "operations": steps}))
    assert check["annotations"][0]["startPoint"] == {"x": 40, "y": 40}
    duplicate = run("apply", source, "--script", "-", "--dry-run", code=2,
                    script=json.dumps({"version": 1, "operations": [number, number, steps[1]]}))
    assert duplicate["operationIndex"] == 1
    same = run("update", "blur.ftif", "--id", identity, "--type", "blur", "--dry-run")
    assert same["annotations"][-1]["amount"] == 23
    before = (work / "new.ftif").read_bytes()
    run("create", source, "-o", "new.ftif", code=2)
    for invalid in ("null", "[]", '{"version":1,"operations":{}}', '{"version":"1","operations":[]}'):
        run("apply", source, "--script", "-", "-o", "bad.ftif", script=invalid, code=2)
    bad = json.loads(script)
    bad["operations"].append({"op": "delete", "ref": "missing"})
    failure = run("apply", source, "--script", "-", "-o", "bad.ftif", script=json.dumps(bad), code=2)
    assert failure["operationIndex"] == 4 and not (work / "bad.ftif").exists()
    assert source.read_bytes() == original and (work / "new.ftif").read_bytes() == before
    move = ("move", "new.ftif", "--id", identity, "--dx", "3", "--dy", "4")
    run(*move, "--in-place", "--dry-run")
    run(*move, "--in-place", "-o", "other.ftif", code=2)
    run(*move, "-o", "new.ftif", code=2)
    run(*move, "--in-place", "--export", "again.png", code=2)
    run("apply", source, "--in-place", "--script", "-", script=script, code=2)
    run("apply", "new.ftif", "--in-place", "--script", "-", script=json.dumps(bad), code=2)
    assert (work / "new.ftif").read_bytes() == before and source.read_bytes() == original
    run("list", "new.ftif", "--previous", code=2)
    run(*move, "--in-place")
    assert run("list", "new.ftif", "--previous")["annotations"] == reopened
    moved = run("list", "new.ftif")["annotations"][-1]
    assert moved["id"] == identity and moved["startPoint"] == {"x": 23, "y": 34}
    batch = {"version": 1, "operations": [{"op": "delete", "id": identity}]}
    run("apply", "new.ftif", "--in-place", "--script", "-", "--export", "edited.png", script=json.dumps(batch))
    assert run("list", "new.ftif")["annotations"] == reopened[:-1]
    assert (work / "edited.png").exists()
    assert run("list", "new.ftif", "--previous")["annotations"][-1] == moved
    deleted = (work / "new.ftif").read_bytes()
    run("restore", "new.ftif", "--in-place", "--dry-run")
    assert (work / "new.ftif").read_bytes() == deleted
    run("restore", "new.ftif", "--in-place")
    assert run("list", "new.ftif")["annotations"][-1] == moved
    assert run("list", "new.ftif", "--previous")["annotations"] == reopened[:-1]
    run("restore", "new.ftif", "-o", "restored.ftif")
    assert run("list", "restored.ftif")["annotations"] == reopened[:-1]
    assert not list(work.glob("*.tmp"))
    print("lv6-remark-cli Linux 无显示服务端到端检查通过")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        exercise(Path(sys.argv[1]), Path(directory))
