import assert from "node:assert/strict";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import test from "node:test";

const web = new URL("../", import.meta.url);
const readJson = (path) => JSON.parse(readFileSync(new URL(path, web), "utf8"));

test("the desktop package has no browser prototype entry or animation library", () => {
  const pkg = readJson("package.json");
  const lock = readJson("package-lock.json");
  for (const name of ["motion", "framer-motion", "motion-dom", "motion-utils"]) {
    assert.equal(pkg.dependencies?.[name], undefined, `unused dependency: ${name}`);
    assert.equal(pkg.devDependencies?.[name], undefined, `unused dev dependency: ${name}`);
    assert.ok(!Object.keys(lock.packages).some((path) => path.endsWith(`/node_modules/${name}`) || path === `node_modules/${name}`),
      `unused lockfile dependency: ${name}`);
  }
  for (const path of ["index.html", "src/main.tsx", "src/App.tsx", "src/index.css",
    "src/components/folderlens/", "src/components/liquid-glass-demo.tsx",
    "src/data/folderLensData.ts", "src/lib/format.ts"]) {
    assert.equal(existsSync(new URL(path, web)), false, `obsolete prototype path: ${path}`);
  }
});

test("the production web bundle serves only the dedicated desktop document", () => {
  const dist = new URL("dist-desktop/", web);
  assert.deepEqual(readdirSync(dist).sort(), ["assets", "desktop.html"]);
  const html = readFileSync(new URL("desktop.html", dist), "utf8");
  for (const ext of ["js", "css"]) {
    const path = html.match(new RegExp(`[\\"'](\\./assets/[^"']+\\.${ext})[\\"']`))?.[1];
    assert.ok(path && existsSync(new URL(path, dist)), `missing relative desktop .${ext} asset`);
  }
});
