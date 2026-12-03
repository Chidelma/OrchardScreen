import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { detectRelease, parseChangelog, readManifestVersion } from './release-changelog.mjs';

test('skips [Unreleased], preserves fenced headings, and strips bottom link refs', () => {
  const md = `# Changelog

## [Unreleased]

- Draft note

## [0.2.0-beta.1] - 2026-12-05

Intro paragraph.

\`\`\`markdown
## Not a version heading
\`\`\`

- Item one

## [0.1.0] - 2026-12-02

Initial release.

[Unreleased]: https://example.com/compare/v0.2.0-beta.1...HEAD
[0.2.0-beta.1]: https://example.com/releases/tag/v0.2.0-beta.1
[0.1.0]: https://example.com/releases/tag/v0.1.0
`;

  const parsed = parseChangelog(md);
  assert.equal(parsed.entries.length, 2);
  assert.equal(parsed.latest.version, '0.2.0-beta.1');
  assert.equal(parsed.latest.date, '2026-12-05');
  assert.equal(parsed.latest.prerelease, true);
  assert.match(parsed.latest.notes, /## Not a version heading/);
  assert.equal(parsed.entries[1].version, '0.1.0');
  assert.equal(parsed.entries[1].prerelease, false);
  assert.equal(parsed.entries[1].notes, 'Initial release.');
});

test('rejects malformed headings, duplicate versions, and empty bodies', () => {
  assert.throws(
    () => parseChangelog('# Changelog\n\n## [v0.2.0]\n\n- Oops\n'),
    /Invalid CHANGELOG\.md heading/,
  );
  assert.throws(
    () => parseChangelog('# Changelog\n\n## [0.2.0]\n\n- A\n\n## [0.2.0]\n\n- B\n'),
    /Duplicate version/,
  );
  assert.throws(
    () => parseChangelog('# Changelog\n\n## [0.2.0]\n\n## [0.1.0]\n\n- A\n'),
    /empty/,
  );
  assert.throws(
    () => parseChangelog('# Changelog\n\n## [0.1.0]\n\n- A\n\n## [Unreleased]\n'),
    /must appear before/,
  );
});

test('detectRelease verifies Directory.Build.props and skips existing tags', () => {
  const dir = mkdtempSync(join(tmpdir(), 'orchard-changelog-'));
  try {
    writeFileSync(
      join(dir, 'CHANGELOG.md'),
      '# Changelog\n\n## [Unreleased]\n\n## [0.2.0-rc.1] - 2026-12-05\n\n- Beta notes\n',
    );
    writeFileSync(
      join(dir, 'Directory.Build.props'),
      "<Project><PropertyGroup><Version Condition=\"'$(Version)' == ''\">0.2.0-rc.1</Version></PropertyGroup></Project>\n",
    );

    assert.equal(readManifestVersion(join(dir, 'Directory.Build.props')), '0.2.0-rc.1');

    const fresh = detectRelease({
      cwd: dir,
      manifestPath: 'Directory.Build.props',
      checkTag: () => false,
    });
    assert.equal(fresh.shouldRelease, true);
    assert.equal(fresh.tag, 'v0.2.0-rc.1');
    assert.equal(fresh.prerelease, true);

    const tagged = detectRelease({
      cwd: dir,
      manifestPath: 'Directory.Build.props',
      checkTag: () => true,
    });
    assert.equal(tagged.shouldRelease, false);

    writeFileSync(
      join(dir, 'Directory.Build.props'),
      '<Project><PropertyGroup><Version>0.1.1</Version></PropertyGroup></Project>\n',
    );
    assert.throws(
      () =>
        detectRelease({
          cwd: dir,
          manifestPath: 'Directory.Build.props',
          checkTag: () => false,
        }),
      /does not match/,
    );
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
