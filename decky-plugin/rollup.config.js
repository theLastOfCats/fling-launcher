import deckyPlugin from "@decky/rollup";
import fs from "node:fs";
import path from "node:path";

const VIRTUAL_ID = "virtual:fling-locales";
const RESOLVED_ID = "\0" + VIRTUAL_ID;

function flingLocalesPlugin() {
  const localesDir = path.resolve(process.cwd(), "../locales");
  return {
    name: "fling-locales",
    resolveId(id) {
      return id === VIRTUAL_ID ? RESOLVED_ID : null;
    },
    load(id) {
      if (id !== RESOLVED_ID) return null;
      const catalogs = {};
      for (const file of fs.readdirSync(localesDir).sort()) {
        if (!file.endsWith(".json")) continue;
        const code = file.slice(0, -".json".length).toLowerCase();
        const raw = JSON.parse(fs.readFileSync(path.join(localesDir, file), "utf8"));
        const subset = {};
        for (const [k, v] of Object.entries(raw)) {
          if (k === "app.name" || k.startsWith("decky.")) subset[k] = v;
        }
        catalogs[code] = subset;
      }
      return `export default ${JSON.stringify(catalogs)};`;
    },
  };
}

const config = deckyPlugin();
config.plugins = [flingLocalesPlugin(), ...(config.plugins ?? [])];

export default config;
