import { cpSync, existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import type { Plugin } from 'vite';
import { defineConfig } from 'vitest/config';
import { svelte } from '@sveltejs/vite-plugin-svelte';

// The notices are generated from the modules that actually land in the bundle, never listed by
// hand: a transitive package that survives minification still owes its copyright line. The file is
// embedded with the other dist files and packed at the root of Acta.Dashboard. The package.json of each
// bundled package goes to dist/sbom, where the package's SBOM is read from.
function thirdPartyNotices(): Plugin {
  return {
    name: 'acta-third-party-notices',
    apply: 'build',
    writeBundle(outputOptions, bundle) {
      const packageDirs = new Set<string>();
      for (const output of Object.values(bundle)) {
        if (output.type !== 'chunk') continue;
        for (const id of Object.keys(output.modules)) {
          const clean = id.replace(/^\0+/, '').split('?', 1)[0].replace(/\\/g, '/');
          const marker = '/node_modules/';
          const idx = clean.lastIndexOf(marker);
          if (idx < 0) continue;
          const rest = clean.slice(idx + marker.length);
          const parts = rest.split('/');
          const pkgName = parts[0]?.startsWith('@') ? `${parts[0]}/${parts[1]}` : parts[0];
          if (!pkgName) continue;
          const pkgDir = resolve(clean.slice(0, idx + marker.length), pkgName);
          if (existsSync(join(pkgDir, 'package.json'))) packageDirs.add(pkgDir);
        }
      }

      const entries = [...packageDirs]
        .map((dir) => {
          const pkg = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8')) as {
            name?: string;
            version?: string;
            private?: boolean;
            license?: string | { type?: string };
            homepage?: string;
            repository?: string | { url?: string };
          };
          if (pkg.private) return null;
          const licenseFile = readdirSync(dir, { withFileTypes: true }).find(
            (e) => e.isFile() && /^(licen[cs]e|copying)/i.test(e.name)
          )?.name;
          const licenseText = licenseFile ? readFileSync(join(dir, licenseFile), 'utf8').trim() : '';
          const licenseName = typeof pkg.license === 'string' ? pkg.license : (pkg.license?.type ?? 'unknown');
          const repo = typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url;
          const source = pkg.homepage ?? repo;
          return { name: pkg.name ?? 'unknown', version: pkg.version ?? '', licenseName, source, licenseText };
        })
        .filter((entry): entry is NonNullable<typeof entry> => entry !== null)
        .sort((a, b) => a.name.localeCompare(b.name));

      if (entries.length === 0) {
        throw new Error('thirdPartyNotices found zero bundled packages; check chunk.modules resolution.');
      }

      const header =
        'Third-party notices for Acta.Dashboard\n\n' +
        'The operator dashboard embedded in this package bundles the open-source components below.\n' +
        'Acta itself is licensed under the Apache License 2.0; see LICENSE in the repository.\n';
      const sections = entries.map((d) => {
        const lines = [`${d.name} ${d.version}`.trim(), `License: ${d.licenseName}`];
        if (d.source) lines.push(`Source: ${d.source}`);
        lines.push('', d.licenseText);
        return lines.join('\n');
      });
      const outDir = outputOptions.dir ?? 'dist';
      writeFileSync(join(outDir, 'THIRD-PARTY-NOTICES.txt'), [header, ...sections].join('\n' + '-'.repeat(80) + '\n'), 'utf8');

      for (const dir of packageDirs) {
        cpSync(join(dir, 'package.json'), join(outDir, 'sbom', relative('node_modules', dir), 'package.json'));
      }
    }
  };
}

export default defineConfig({
  plugins: [svelte(), thirdPartyNotices()],
  base: './',
  resolve: {
    conditions: ['browser']
  },
  test: {
    environment: 'jsdom',
    include: ['src/**/*.component.test.ts'],
    setupFiles: ['./src/test-setup.ts']
  },
  // One JS file and one CSS file, deliberately. dist is embedded into the Acta.Dashboard assembly,
  // so route-level code splitting cannot shrink what ships - it only spreads the same bytes over
  // more requests, and it lets a redeploy strand an open session on chunk names the new assembly no
  // longer has. Total size is the thing that matters, and scripts/size-budget.mjs holds the line on
  // it in CI. Before adding rollupOptions.output chunking here, read the reasoning written there.
  build: {
    manifest: true,
    outDir: 'dist',
    emptyOutDir: true
  }
});
