"""D129 比较投影 v1。运行 python3 tools/test_compiler_contract.py -v，独立于门禁耗时。"""
import codecs
import hashlib
import json
from pathlib import Path
import random
import re
import shlex
import subprocess
import tempfile
import unittest

import check_boundaries as boundary
import static_gate_common as common

ROOT = Path(__file__).resolve().parents[1]
SEED = 66129


def config(raw, identity="example.cfg"):
    data = raw if isinstance(raw, bytes) else raw.encode()
    return common.analyzer_config_state(identity, data, hashlib.sha256(data).hexdigest())[0]


def roslyn(rows):
    """在临时目录直接链接回执任务源码，逐项与本机 SDK 的独立解析结果对照。"""
    dotnet = common.find_dotnet()
    version = subprocess.check_output([dotnet, "--version"], text=True).strip()
    sdks = subprocess.check_output([dotnet, "--list-sdks"], text=True)
    sdk = Path(re.search(rf"^{re.escape(version)} \[(.+)\]$", sdks, re.M)[1]) / version
    major = version.split(".")[0]
    packs = sdk.parent.parent / "packs/Microsoft.NETCore.App.Ref"
    refs = max(packs.glob(f"{major}.*"), key=lambda p: tuple(map(int, p.name.split(".")))) / "ref" / f"net{major}.0"
    with tempfile.TemporaryDirectory() as path:
        directory = Path(path)
        libraries = ["Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp", "Microsoft.Build.Framework"]
        for name in ("one.cfg", "two.cfg", "one.cfg,two.cfg", "one.cfg;two.cfg"):
            (directory / name).touch()
        sources = ["ManifestTask", "AuditReceipt", "CompilationSnapshot", "Json"]
        command = [dotnet, str(sdk / "Roslyn/bincore/csc.dll"), "/noconfig", "/nologo", "/nullable:enable",
                   "/out:probe.dll", *[f"-r:{p}" for p in refs.glob("*.dll")],
                   *[f"-r:{sdk}/{lib}.dll" for lib in libraries],
                   *[str(ROOT / common.TOOL_DIR / (name + ".cs")) for name in sources],
                   str(ROOT / "tools/fixtures/CompilerProbe.cs")]
        subprocess.run(command, cwd=directory, check=True)
        output = subprocess.check_output([dotnet, "exec", "--runtimeconfig", str(sdk / "MSBuild.runtimeconfig.json"),
                                          "probe.dll", str(sdk)], cwd=directory, text=True, input=json.dumps(rows))
        return [json.loads(line) for line in output.splitlines()]


class Projection(unittest.TestCase):
    def contrast(self, number, a, b, other):
        with self.subTest(row=number):
            self.assertEqual(a, b)
            self.assertNotEqual(a, other)

    def test_01_10_warning_effects(self):
        rows = [
            (["/nowarn:168"], ["-NoWaRn:168"], ["/warnaserror:168"]),
            (["/nowarn:+00168"], ["/nowarn:CS0168"], ["/nowarn:cs0168"]),
            (["/nowarn:A,B"], ["/nowarn:B; A"], ["/nowarn:A\tB"]),
            (["/nowarn:A,B"], ["/nowarn:B,A,B"], ["/nowarn:A,C"]),
            (["/nowarn:A,B"], ['/nowarn:"A,B"'], ['/nowarn:"A","B"']),
            (["/nowarn:nullable"], ["/nowarn:NuLlAbLe"], ["/nowarn:CS8600"]),
            (["/warnaserror"], ["-WARNASERROR+"], ["/warnaserror-"]),
            (["/warnaserror+", "/warnaserror-:CA1"], ["/warnaserror", "/warnaserror-:CA1"],
             ["/warnaserror-:CA1", "/warnaserror+"]),
            (['/warn:" 10 "'], ["-W:+010"], ["/warn:9"]),
            (["/nullable+"], ['-NuLlAbLe:"EnAbLe"'], ["/nullable:warnings"]),
        ]
        rng = random.Random(SEED)
        generated = []
        for switch in ("nowarn", "warnaserror", "warnaserror-", "warnaserror+"):
            for _ in range(12):
                ids = ["CA1305", rng.choice(["168", "+00168", "CS0168", "0000168"]), "IDE0055", "CA1305"]
                rng.shuffle(ids)
                generated.append([f"-{switch}:" + "".join(x + rng.choice(" ,;") for x in ids[:-1]) + ids[-1]])
        extra = [["/warnaserror-:LV6B001", "/warnaserror+"], ["/analyzerconfig:one.cfg,two.cfg"],
                 ['/analyzerconfig:"one.cfg,two.cfg"'], ['/analyzerconfig:"one.cfg;two.cfg"'],
                 ["/warnaserror:CA1305"], ["/warnaserror+:CA1305"], ["/warnaserror-:CA1305"]]
        results = roslyn([v for row in rows for v in row] + generated + extra)
        policies = [r["warning_options"] for r in results]
        for n in range(10):
            self.contrast(n + 1, *policies[3*n:3*n+3])
        for i in range(30, 78, 12):
            self.assertEqual(policies[i:i+12], [policies[i]] * 12)
        self.assertEqual(results[-7]["explicit_lv6"], ["LV6B001"])
        self.assertEqual(policies[-7]["specific"], {})
        self.assertEqual([[e["index"] for e in r["csc_config_inputs"]] for r in results[-6:-3]], [[0, 1], [0], [0]])
        self.contrast(8, *policies[-3:])

    def test_11_16_sdk(self):
        """求值真实 SDK 选择目标。比较当前生效的程序集、配置资产及告警波次。"""
        cache = {}

        def evaluate(mode="", level=None, style="false"):
            key = mode, level, style
            if key in cache:
                return cache[key]
            cmd = [common.find_dotnet(), "msbuild", common.PROJECTS["Lv6.Remark.Tiff"], "-nologo", "-nr:false",
                   "-tl:off", "-v:quiet", "-p:Configuration=Release", "-p:Platform=x64",
                   "-getProperty:AnalysisMode,AnalysisLevel,WarningLevel,EnforceCodeStyleInBuild,NETCoreSdkRoot",
                   "-getItem:EditorConfigFiles,Analyzer", "-p:AnalysisMode=" + mode, "-p:EnforceCodeStyleInBuild=" + style]
            if level is not None:
                cmd.append("-p:AnalysisLevel=" + level)
            if level not in ("", "None", "4.0"):
                cmd.append("-target:AddGlobalAnalyzerConfigForPackage_MicrosoftCodeAnalysisNetAnalyzers;"
                           "AddGlobalAnalyzerConfigForPackage_MicrosoftCodeAnalysisCSharpCodeStyle")
            data = json.loads(subprocess.check_output(cmd, cwd=ROOT, text=True))
            props, items = data["Properties"], data["Items"]
            root = Path(props["NETCoreSdkRoot"])
            paths = [Path(e["FullPath"]) for e in items["EditorConfigFiles"] if Path(e["FullPath"]).is_relative_to(root)]
            analyzers = {e["FullPath"] for e in items["Analyzer"]}
            configs = [common.ConfigInput("", str(p), "sdk", str(p), (), "") for p in paths]
            manifest = dict(project=dict(name="Lv6.Remark.Tiff", sdk_root=str(root)), properties=props,
                            items={"Analyzer": []})
            # 求值探针不执行编译前的冲突消解，定义方由 A33 实产单独核对。
            selection = common.sdk_selection(ROOT, manifest, {"analyzers": analyzers}, common.BuildContext(), configs, [])
            cache[key] = selection, paths, props["WarningLevel"]
            return cache[key]

        self.contrast(11, evaluate(), evaluate("dEfAuLt"), evaluate("None"))
        self.contrast(12, evaluate("All"), evaluate("AllEnabledByDefault"), evaluate("AllDisabledByDefault"))
        self.contrast(13, evaluate(), evaluate(level="10.0"), evaluate(level=""))
        self.contrast(14, evaluate(level="10"), evaluate(level="10.0.0"), evaluate(level="010.0"))
        self.contrast(14, evaluate(level="latest"), evaluate(level="11.0"), evaluate(level="preview"))
        self.contrast(14, evaluate(level="None"), evaluate(level="4.0"), evaluate(level="10.0"))
        self.contrast(15, evaluate(), evaluate("Recommended", "10-Default"), evaluate("Default", "10-None"))
        for s in ["FALSE", "off", "no"]:
            self.contrast(16, evaluate(), evaluate(style=s), evaluate(style="yes"))
        self.contrast(16, evaluate(style="true"), evaluate(style="on"), evaluate())
        self.assertIn("AnalysisLevel", evaluate(level="010.0")[0]["opaque"])

    def test_17_30_body(self):
        severity = "dotnet_diagnostic.ca1305.severity"
        category = "dotnet_analyzer_diagnostic.category-style.severity"
        rows = [
            ("is_global=true", "IS_GLOBAL:", "[*]\nis_global=true"),
            ("root=false", "", "root=true"),
            ("is_global=false", "is_global=x\nglobal_level=+000", "is_global=true\nglobal_level=-1"),
            (severity+"=warning", severity.upper()+":WARNING", severity+"=none"),
            ("generated_code=true", "Generated_Code=TRUE", "generated_code=false"),
            (category+"=silent", category.upper()+"=Silent", category+"=suggestion"),
            ("Δ_key=Text", "δ_KEY=Text", "δ_KEY2=Text"),
            ("x=Value", "\tx\xa0=\tValue\xa0", "x=Va lue"),
            ("x=Value", "x:Value", "x:Va:lue"),
            ("x=unset", "x:UNSET", 'x="unset"'),
            ("[a]\nx=v", ";a\n[a] # a\nx=v;note", "[b]\nx=v"),
            (b"x=v", codecs.BOM_UTF16_BE + "x=v".encode("utf-16-be"), codecs.BOM_UTF8*2 + b"x=v"),
            ("a=b\nx=z", "a=b\u2029x=z\r", "a=b\vx=z"),
            (severity+"=none\ngenerated_code=true", "generated_code=true\n"+severity+"=none",
             "generated_code=true\n"+severity+"=none\ngenerated_code=true"),
        ]
        for number, row in enumerate(rows, 17):
            self.contrast(number, *(common.config_admission_key(config(raw)) for raw in row))
        for identity in ("a.cfg", ".globalconfig", "sdk:config/a.globalconfig", "nuget:P/1.0/a.cfg"):
            default = 100 if identity == ".globalconfig" else 0
            for value in ("TRUE", "false", "", "private"):
                self.contrast(17, *(common.config_projection_hash(config(text, identity)) for text in (
                    "is_global=true", f"is_global={value}\nglobal_level=+0{default}", "is_global=true\nglobal_level=7")))
        for a, b in [("X", "x"), ("A B", "A  B"), ("A", '"A"')]:
            self.assertNotEqual(config("private="+a), config("private="+b))
        for a, b in [("a=v\nb=z", "b=z\na=v"), ("generated_code=true\ngenerated_code=false",
                                                "generated_code=false\ngenerated_code=true")]:
            self.assertNotEqual(config(a), config(b))
        for text in ["root=no", "root=true\nroot=true", "is_global=x\nglobal_level=2147483648", "x=\\q",
                     "x=\u2002v", "é=v", "generated_code=yes", *[severity+"="+v for v in ('"warning"', "warn", "hidden")]]:
            raw = text.encode()
            self.assertEqual(config(raw)["opaque_bytes"], raw.hex())
            self.assertEqual(config(raw)["opaque_sha256"], hashlib.sha256(raw).hexdigest())
            self.assertNotEqual(common.config_projection_hash(config(raw)), common.config_projection_hash(config(raw+b" ")))

    def test_combinations(self):
        rng = random.Random(SEED)
        for identity in ("a.editorconfig", "a.cfg", ".globalconfig", "sdk:build/a.cfg", "nuget:Review/1.0/a.cfg"):
            for value in ("", "AbCd", "a:b", '"ab"'):
                plain = f"[*.cs]\nprivate={value}\ngenerated_code=true"
                expected = common.config_projection_hash(config(plain, identity))
                for _ in range(24):
                    encoding = rng.choice(["utf-8", "utf-8-sig", "utf-16", "utf-16-be", "utf-32-le"])
                    bom = {"utf-16-be": codecs.BOM_UTF16_BE, "utf-32-le": codecs.BOM_UTF32_LE}.get(encoding, b"")
                    lines = ["[*.cs] # note", f"PrIvAtE\xa0:\t{value} ;comment", "Generated_code=TRUE"]
                    lines.insert(rng.randrange(4), rng.choice(["", ";note", "#note"]))
                    data = bom + rng.choice(["\n", "\r", "\r\n", "\x85", "\u2028", "\u2029"]).join(lines).encode(encoding)
                    self.assertEqual(common.config_projection_hash(config(data, identity)), expected)
                    self.assertNotEqual(common.config_projection_hash(config(data + "\nx=1".encode(encoding), identity)), expected)

    def test_31_34_paths_and_order(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "sub").mkdir()
            (root / "a").touch()
            (root / "alias").symlink_to(root / "a")
            def lexical(raw):
                return common.compiler_config_path(raw, root).lexical
            self.contrast(31, lexical('"sub/../a"'), lexical(str(root / "a")), lexical("sub/a"))
            self.contrast(32, lexical("a"), lexical("./a"), lexical("A"))
            self.assertNotEqual(lexical("sub/a"), lexical(r"sub\a"))
            self.contrast(33, lexical("alias"), lexical("sub/../alias"), lexical("a"))
            self.assertFalse(common._exact_file(root / "alias", root, Path("alias")))
        records = {k: config(v) for k, v in {"a": "is_global=1", "b": "is_global=x\nglobal_level=2",
                   "c": "is_global=true", "o": "x=1", "u": "is_global=1\nroot=?"}.items()}
        def order(value):
            return common._config_order([common.ConfigInput("", "", "", k, (), "") for k in value], records)
        for other in ["cba", "abbc", "aobc", "aucb"]:
            self.contrast(34, order("abc"), order("bac"), order(other))
        self.assertNotEqual(order("aub"), order("bua"))
        self.assertNotEqual(order("aob"), order("boa"))
        self.assertNotEqual(order("abc"), order("ab"))
        self.assertEqual(common.config_admission_key(dict(records["a"], projects=["B", "A"])),
                         common.config_admission_key(dict(records["a"], projects=["A", "B"])))

    def test_prompt(self):
        opts = boundary.parse_args(["--repo", "repo space", "--baseline", "b 'b", "--audit-dir", "audit 1"])
        change = boundary.Finding(boundary.CHANGED, boundary._GUARDED_CONFIG, "change")
        hard = boundary.Finding(boundary.HARD, "rule", "error")
        def hint(findings, recovery="", migration=False):
            result = boundary.admission(ROOT, findings, opts, recovery, migration)
            return shlex.split(result.hint[result.hint.index("python3"):])
        cmd = hint([change])
        self.assertEqual(cmd[2:8], ["--repo", "repo space", "--baseline", "b 'b", "--audit-dir", "audit 1"])
        self.assertEqual(cmd[-4:], ["--write-baseline", "--force", "--note", "Dxxx: 原因"])
        self.assertNotIn("--write-baseline", hint([hard, change]))
        self.assertEqual(hint([], "restore")[-2:], ["--write-baseline", "--force"])
        self.assertEqual(hint([], "old", True)[-1], "D129: 迁移原因")
        self.assertEqual(hint([boundary.Finding(boundary.STALE, "item", "stale")])[-1], "--write-baseline")


if __name__ == "__main__":
    unittest.main()
