const fs = require("node:fs");
const path = require("node:path");
const { createInstrumenter } = require("istanbul-lib-instrument");
const { createCoverageMap } = require("istanbul-lib-coverage");

const directory = process.argv[3];
const file = name => path.join(directory, name);
const read = name => JSON.parse(fs.readFileSync(file(name), "utf8"));
const write = (name, value) => fs.writeFileSync(file(name), JSON.stringify(value, null, 2));

if (process.argv[2] === "prepare") {
  const map = createCoverageMap({});
  const instrumenter = createInstrumenter({
    coverageGlobalScope: "globalThis", coverageGlobalScopeFunc: false
  });
  for (const name of fs.readdirSync("wwwroot/js", { recursive: true })) {
    if (!name.endsWith(".js")) continue;
    const source = "wwwroot/js/" + name.replaceAll("\\", "/");
    fs.mkdirSync(path.dirname(file(name)), { recursive: true });
    fs.writeFileSync(file(name), instrumenter.instrumentSync(fs.readFileSync(source, "utf8"), source));
    map.addFileCoverage(instrumenter.lastFileCoverage());
  }
  write("baseline.json", map);
} else if (process.argv[2] === "report") {
  const razor = createCoverageMap(read("baseline.json"));
  for (const snapshot of read("razor-snapshots.json")) razor.merge(snapshot);
  write("razor-summary.json", razor.getCoverageSummary().toJSON());
  const map = createCoverageMap(read("baseline.json"));
  for (const snapshot of read("snapshots.json")) {
    for (const key of Object.keys(snapshot)) {
      if (!map.files().includes(key)) throw Error("Script inesperado: " + key);
    }
    map.merge(snapshot);
  }
  const report = {};
  for (const key of map.files()) {
    const coverage = map.fileCoverageFor(key);
    const { lines, branches } = coverage.toSummary().toJSON();
    report[key] = { lines, branches, missedLines: coverage.getUncoveredLines(),
      missedBranches: Object.entries(coverage.b).flatMap(([id, hits]) =>
        hits.flatMap((count, index) => count ? [] : [{ id, index, line: coverage.branchMap[id].line }])) };
    if (!lines.covered) process.exitCode = 1;
  }
  report.total = map.getCoverageSummary().toJSON();
  if (!report.total.lines.total) throw Error("Nenhuma linha instrumentada");
  write("summary.json", report);
  console.log(report.total);
} else throw Error("Use prepare ou report");
