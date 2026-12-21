"""Testes de mutação dirigidos à sessão sintética, sem modificar a árvore de trabalho."""
from contextlib import contextmanager
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
STUB = Path("tools/ControlIdDeviceStub")
TESTS = Path("tests/Integracao.ControlID.PoC.Tests")
PROJECT = TESTS / "Integracao.ControlID.PoC.Tests.csproj"
LIFETIME = "Session_lifetime_is_absolute_and_preserved_across_reset"
ROTATION = "Strict_session_rotation_rejects_stale_and_ambiguous_queries_without_ending_the_current_session"
MODEL = "Strict_session_matches_model_after_every_four_step_trace_prefix"
MUTATIONS = [
    ("novo login herda prazo anterior", "StubState", "Session, _clock.GetTimestamp()",
     "Session, _session.Started ?? _clock.GetTimestamp()", MODEL),
    ("logout não encerra sessão", "StubState", "Started = null", "Started = _session.Started", MODEL),
    ("limite inclusivo", "StubState", "< _sessionLifetime", "<= _sessionLifetime", LIFETIME),
    ("prazo fixo", "StubState", "TimeSpan.FromSeconds(sessionLifetimeSeconds)",
     "TimeSpan.FromSeconds(sessionLifetimeSeconds == 0 ? 0 : 10)", LIFETIME),
    ("reset perde prazo", "StubRuntimeState", "new StubState(StrictContract, sessionLifetimeSeconds, clock)",
     "new StubState(StrictContract, 0, clock)", LIFETIME),
    ("login reutiliza sessão", "StubState", "_strictContract ? NewFixtureSession() : Session",
     "Session", ROTATION),
    ("logout antigo encerra sessão", "StubState", "? MatchesSession(query)", "? query.Count > 0", ROTATION),
    ("validade ignora logout", "StubEndpointRouter", "state.ProbeSessionActive && state.MatchesSession",
     "state.MatchesSession", ROTATION),
    ("reinicialização preserva contadores antigos", "StubRuntimeState", "_requests.Clear();",
     "", "In_flight_logout_cannot_close_a_replacement_session"),
    ("prazo aplicado no modo permissivo", "StubState",
     "strictContract ? TimeSpan.FromSeconds(sessionLifetimeSeconds) : TimeSpan.Zero",
     "TimeSpan.FromSeconds(sessionLifetimeSeconds)", LIFETIME),
]


def prepare(work):
    for path in (Path("global.json"), Path("Directory.Build.props"), STUB / "ControlIdDeviceStub.csproj",
                 STUB / "packages.lock.json", STUB / "Properties/AssemblyInfo.cs",
                 TESTS / "Tools/StubPipelineTests.cs", TESTS / "Tools/StubRouterJourneyTests.cs"):
        (work / path).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / path, work / path)
    for source in (ROOT / STUB).glob("*.cs"):
        shutil.copyfile(source, work / STUB / source.name)
    # Keep the original assembly name, packages and alias, but no application or proxy.
    project = ET.parse(ROOT / PROJECT)
    for group in project.findall("ItemGroup"):
        for ref in group.findall("ProjectReference"):
            if ref.get("Aliases") != "ControlIdDeviceStub":
                group.remove(ref)
    project.write(work / PROJECT, encoding="utf-8")
    (work / "NuGet.Config").write_text(
        "<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")


def dotnet(work, *args):
    result = subprocess.run(["dotnet", *args], cwd=work, timeout=120, capture_output=True,
                            env={**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
    if result.returncode and args[0] != "test":
        raise RuntimeError(f"Falha em dotnet {args[0]}: " +
                           result.stdout.decode(errors="replace")[-1200:])
    return result.returncode


def run(work, index):
    dotnet(work, "build", PROJECT, "--no-restore", "-v:q")
    report = f"run-{index}.trx"
    code = dotnet(work, "test", PROJECT, "--no-build", "--results-directory", work,
                  "--logger", f"trx;LogFileName={report}")
    return validate_report(ET.parse(work / report).getroot(), code)


def validate_report(root, code):
    rows = root.findall("./{*}Results/{*}UnitTestResult")
    names = sorted(row.attrib["testName"] for row in rows)
    failures = [row for row in rows if row.get("outcome") == "Failed"]
    summary = root.find("./{*}ResultSummary")
    counters = root.find("./{*}ResultSummary/{*}Counters")
    expected = {"total": len(names), "executed": len(names),
                "passed": len(names) - len(failures), "failed": len(failures)}
    if (summary is None or summary.get("outcome") != ("Failed" if failures else "Completed")
            or counters is None or any(counters.get(k) != str(v) for k, v in expected.items())
            or any(info.get("outcome") in ("Error", "Aborted", "Failed")
                   for info in summary.findall(".//{*}RunInfo"))):
        raise RuntimeError("Resumo TRX inconsistente ou execução interrompida.")
    if not names or code != int(bool(failures)) or any(row.get("outcome") not in ("Passed", "Failed") for row in rows):
        raise RuntimeError("Execução incompleta ou inválida.")
    return names, failures


@contextmanager
def workspace():
    work = Path(tempfile.mkdtemp(prefix="poc-stub-mutations-"))
    try:
        yield work
    finally:
        # O Windows pode manter arquivos do testhost em uso após o encerramento.
        for attempt in range(6):
            try:
                shutil.rmtree(work)
                break
            except OSError as error:
                if getattr(error, "winerror", None) not in (5, 32, 145) or attempt == 5:
                    raise
                time.sleep(0.1 * 2**attempt)


def main():
    with workspace() as work:
        prepare(work)
        dotnet(work, "restore", PROJECT, "--configfile", work / "NuGet.Config")
        baseline, failures = run(work, 0)
        if failures:
            raise RuntimeError("A linha de base falhou.")
        print(f"Base: {len(baseline)} testes aprovados.", flush=True)
        missed = 0
        for index, (label, file, old, new, expected) in enumerate(MUTATIONS, 1):
            path = work / STUB / (file + ".cs")
            source = path.read_text(encoding="utf-8")
            if source.count(old) != 1:
                raise RuntimeError(f"Alvo ausente ou ambíguo: {label}")
            path.write_text(source.replace(old, new), encoding="utf-8")
            names, failures = run(work, index)
            path.write_text(source, encoding="utf-8")
            if names != baseline:
                raise RuntimeError("O conjunto de testes mudou.")
            for row in failures:
                message = row.findtext("./{*}Output/{*}ErrorInfo/{*}Message", "")
                if not message.lstrip().startswith("Assert."):
                    raise RuntimeError(f"Falha sem asserção reconhecida: {label}")
            detected = any(row.attrib["testName"].partition("(")[0].split(".")[-1] == expected
                           for row in failures)
            missed += int(not detected)
            print(f"{label}: {'detectada' if detected else 'não comprovada'}", flush=True)
        print(f"Detecções: {len(MUTATIONS) - missed}/{len(MUTATIONS)}")
        return int(missed > 0)


if __name__ == "__main__":
    raise SystemExit(main())
