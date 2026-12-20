"""Conferir os dois relatórios do perfil completo, sem descartar Razor."""

import argparse
import json
from collections import Counter
from pathlib import Path
import xml.etree.ElementTree as ET


APP = "Integracao.ControlID.PoC.dll"
STUB = "ControlIdDeviceStub.dll"
PROXY = "ControlIdCallbackSigningProxy.dll"
DOMAINS = {
    (APP, ".cs"): "Aplicação C#",
    (APP, ".cshtml"): "Razor",
    (STUB, ".cs"): "Simulador",
    (PROXY, ".cs"): "Proxy",
}
KEYS = ("lines-covered", "lines-valid", "branches-covered", "branches-valid")


def count_hits(row, metric, hits):
    for value in hits:
        if type(value) is not int or value < 0:
            raise ValueError("Contagem de execuções inválida.")
        row[metric + "-valid"] += 1
        row[metric + "-covered"] += int(value > 0)


def summarize(data, totals):
    if set(data) != {module for module, _ in DOMAINS}:
        raise ValueError("Conjunto de módulos diferente do perfil completo.")
    rows = {name: Counter() for name in DOMAINS.values()}
    for module, files in data.items():
        for filename, classes in files.items():
            domain = DOMAINS.get((module, Path(filename).suffix.lower()))
            if domain is None:
                raise ValueError("Origem não classificada no perfil completo.")
            for methods in classes.values():
                for method in methods.values():
                    count_hits(rows[domain], "lines", method["Lines"].values())
                    count_hits(rows[domain], "branches", (b["Hits"] for b in method["Branches"]))
    for name, row in rows.items():
        if not row["lines-valid"] or not row["branches-valid"]:
            raise ValueError(f"Domínio sem medição: {name}.")
    # O XML por linha pode omitir saltos; confira o cabeçalho global com o JSON.
    total = sum(rows.values(), Counter())
    if any(total[key] != int(totals[key]) for key in KEYS):
        raise ValueError("Totais divergentes entre JSON e XML.")
    rows["Total .NET"] = total
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="Diretório de uma única coleta do Coverlet")
    parser.add_argument("--require-complete", action="store_true",
                        help="Exigir todas as linhas e ramificações instrumentadas, sem arredondamento")
    args = parser.parse_args()
    try:
        with (args.directory / "coverage.json").open(encoding="utf-8-sig") as source:
            data = json.load(source)
        totals = ET.parse(args.directory / "coverage.cobertura.xml").getroot().attrib
        rows = summarize(data, totals)
    except (OSError, ET.ParseError, ValueError, KeyError, TypeError, AttributeError) as error:
        parser.error(f"Não foi possível validar a coleta: {error}")
    for name, row in rows.items():
        print(f"{name}: {row['lines-covered']}/{row['lines-valid']} linhas; "
              f"{row['branches-covered']}/{row['branches-valid']} ramificações; "
              f"{row['branches-valid'] - row['branches-covered']} ramificações pendentes")
    total = rows["Total .NET"]
    if args.require_complete and any(total[f"{metric}-covered"] != total[f"{metric}-valid"]
                                     for metric in ("lines", "branches")):
        parser.exit(1, "Cobertura incompleta: há linhas ou ramificações sem execução.\n")


if __name__ == "__main__":
    main()
