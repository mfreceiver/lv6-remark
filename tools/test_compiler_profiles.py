"""A33 真实编译夹具。仅由隔离副本调用。"""
from pathlib import Path
import sys

from static_gate_common import (
    AUDIT_TARGETS, BUILD_ARGUMENTS, BUILD_META_SCHEMA, PROJECTS, TOOL_NAME,
    BuildContext, build_static_audit_tool, find_dotnet, new_token, run_audited_solution_build,
    run_command, validate_receipt, read_json, write_json, observe_project_configurations,
)


def build(profile):
    repo = Path.cwd()
    audit = repo / "artifacts" / profile / "audit"
    context = (BuildContext(configuration="Debug") if profile == "debug" else
               BuildContext("recommended", "Release", str(audit.parent / "outputs")))
    nonce, dotnet = new_token(), find_dotnet()
    dll, _ = build_static_audit_tool(repo, dotnet, audit, nonce, context=context)
    if profile == "debug":
        return run_audited_solution_build(repo, dotnet, audit, nonce, dll, context=context)[0]
    name = "Lv6.Remark.Tiff"
    args = [dotnet, "build", PROJECTS[name], "-c", "Release", "-p:Platform=x64",
            "-p:TreatWarningsAsErrors=false", "--no-incremental", *context.arguments(name),
            f"-p:CustomAfterDirectoryBuildTargets={repo / AUDIT_TARGETS}", f"-p:Lv6AuditNonce={nonce}",
            f"-p:Lv6AuditDir={audit}", f"-p:Lv6AuditAssemblyFile={dll}", *BUILD_ARGUMENTS]
    code, _ = run_command(args, cwd=repo, log=audit / "build.txt")
    if code:
        return code
    receipts = {}
    for path in audit.glob("*.receipt.json"):
        data = read_json(path, "A33")
        key = data["project"]["name"]
        receipts[key] = validate_receipt(data, path, key, nonce)
    assert set(receipts) == {name, TOOL_NAME}
    seen = observe_project_configurations(repo, audit, receipts, context=context)
    assert not seen.violations, seen.violations
    assert seen.commands[name]["warnings"]["general"] == "Default"
    assert seen.commands[TOOL_NAME]["warnings"]["general"] == "Error"
    write_json(audit / "build.json", dict(schema=BUILD_META_SCHEMA, nonce=nonce, context=vars(context),
                                          exit_code=0, log="build.txt"))
    return 0


if __name__ == "__main__":
    sys.exit(build(sys.argv[1]))
