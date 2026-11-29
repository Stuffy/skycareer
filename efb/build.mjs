// Builds the EFB shell into package/html_ui/efb_ui/efb_apps/SkyCareerEfb.
// The output is checked in: the .NET build and tools/release.ps1 copy it without Node.
import * as esbuild from "esbuild";
import { copyFileSync, mkdirSync } from "fs";

const appName = "SkyCareerEfb";
const outDir = `package/html_ui/efb_ui/efb_apps/${appName}`;

// MSFS loads the SDK as the global `msfssdk`; it must not be bundled a second time.
const msfsSdkGlobal = {
  name: "msfs-sdk-global",
  setup(build) {
    build.onResolve({ filter: /^@microsoft\/msfs-sdk$/ }, () => ({ path: "msfssdk", namespace: "global-externals" }));
    build.onLoad({ filter: /.*/, namespace: "global-externals" }, () => ({ contents: "module.exports = msfssdk;", loader: "js" }));
  },
};

mkdirSync(`${outDir}/Assets`, { recursive: true });

await esbuild.build({
  entryPoints: [`src/${appName}.tsx`],
  outfile: `${outDir}/${appName}.js`,
  bundle: true,
  minify: true,
  format: "iife",
  target: "es2017",
  jsxFactory: "FSComponent.buildComponent",
  jsxFragment: "FSComponent.Fragment",
  define: { BASE_URL: JSON.stringify(`coui://html_ui/efb_ui/efb_apps/${appName}`) },
  plugins: [msfsSdkGlobal],
  logLevel: "info",
});

copyFileSync("src/app-icon.svg", `${outDir}/Assets/app-icon.svg`);
