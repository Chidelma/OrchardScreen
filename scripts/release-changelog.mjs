import { execFileSync } from 'node:child_process';
import { appendFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

export const SEMVER_PATTERN = /^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/;
const VERSION_HEADING_PATTERN =
  /^## \[(\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)\](?:\s+-\s+(\d{4}-\d{2}-\d{2}))?\s*$/;
const UNRELEASED_HEADING_PATTERN = /^## \[Unreleased\]\s*$/;
const FENCE_PATTERN = /^ {0,3}(`{3,}|~{3,})/;
const LINK_REF_PATTERN = /^\[[^\]]+\]:\s+\S+/;

function trimReleaseBody(lines) {
  let start = 0;
  let end = lines.length;

  while (end > start && lines[end - 1].trim() === '') end--;

  let refEnd = end;
  while (refEnd > start && LINK_REF_PATTERN.test(lines[refEnd - 1].trim())) refEnd--;
  if (refEnd < end) {
    end = refEnd;
    while (end > start && lines[end - 1].trim() === '') end--;
  }

  while (start < end && lines[start].trim() === '') start++;
  return lines.slice(start, end).join('\n');
}

export function parseChangelog(markdown) {
  const lines = markdown.replace(/\r\n/g, '\n').split('\n');
  const entries = [];
  const seen = new Set();

  let sawUnreleased = false;
  let current = null;
  let fenceChar = null;
  let fenceLength = 0;

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const lineNo = i + 1;

    const fenceMatch = FENCE_PATTERN.exec(line);
    if (fenceMatch) {
      const marker = fenceMatch[1];
      if (!fenceChar) {
        fenceChar = marker[0];
        fenceLength = marker.length;
      } else if (
        marker[0] === fenceChar &&
        marker.length >= fenceLength &&
        line.trim() === marker
      ) {
        fenceChar = null;
        fenceLength = 0;
      }
      if (current) current.lines.push(line);
      continue;
    }

    if (!fenceChar && line.startsWith('## ')) {
      if (UNRELEASED_HEADING_PATTERN.test(line)) {
        if (sawUnreleased) {
          throw new Error(`Duplicate [Unreleased] heading in CHANGELOG.md at line ${lineNo}.`);
        }
        if (entries.length > 0) {
          throw new Error(
            `[Unreleased] heading in CHANGELOG.md at line ${lineNo} must appear before released versions.`,
          );
        }
        sawUnreleased = true;
        current = null;
        continue;
      }

      const match = VERSION_HEADING_PATTERN.exec(line);
      if (!match) {
        throw new Error(
          `Invalid CHANGELOG.md heading at line ${lineNo}: "${line}". Expected "## [X.Y.Z]" or "## [X.Y.Z] - YYYY-MM-DD".`,
        );
      }

      const [, version, date = null] = match;
      if (seen.has(version)) {
        throw new Error(`Duplicate version "${version}" in CHANGELOG.md at line ${lineNo}.`);
      }
      seen.add(version);

      current = {
        version,
        date,
        prerelease: version.includes('-'),
        lines: [],
      };
      entries.push(current);
      continue;
    }

    if (current) current.lines.push(line);
  }

  const parsed = entries.map((entry) => {
    const notes = trimReleaseBody(entry.lines);
    if (!notes) {
      throw new Error(`Release notes for version "${entry.version}" in CHANGELOG.md are empty.`);
    }
    return {
      version: entry.version,
      date: entry.date,
      prerelease: entry.prerelease,
      notes,
    };
  });

  return {
    entries: parsed,
    latest: parsed[0] ?? null,
  };
}

export function readManifestVersion(manifestPath) {
  const content = readFileSync(manifestPath, 'utf8');
  const match = /<Version(?:\s+[^>]*)?>([^<]+)<\/Version>/.exec(content);
  const version = match ? match[1].trim() : '';

  if (!SEMVER_PATTERN.test(version)) {
    throw new Error(`Invalid or missing SemVer <Version> in ${manifestPath}: "${version}".`);
  }
  return version;
}

export function tagExists(tag, cwd = process.cwd()) {
  try {
    execFileSync('git', ['rev-parse', '--verify', '--quiet', `refs/tags/${tag}`], {
      cwd,
      stdio: 'ignore',
    });
    return true;
  } catch {
    return false;
  }
}

export function detectRelease({
  changelogPath = 'CHANGELOG.md',
  manifestPath,
  checkTag = tagExists,
  cwd = process.cwd(),
}) {
  const { latest } = parseChangelog(readFileSync(resolve(cwd, changelogPath), 'utf8'));
  const manifestVersion = manifestPath
    ? readManifestVersion(resolve(cwd, manifestPath))
    : null;

  if (!latest) {
    return {
      shouldRelease: false,
      version: '',
      tag: '',
      prerelease: false,
      notes: '',
    };
  }

  if (manifestVersion !== null && manifestVersion !== latest.version) {
    throw new Error(
      `Manifest version (${manifestVersion} in ${manifestPath}) does not match latest CHANGELOG.md version (${latest.version}).`,
    );
  }

  const tag = `v${latest.version}`;
  const shouldRelease = !checkTag(tag, cwd);

  return {
    shouldRelease,
    version: latest.version,
    tag,
    prerelease: latest.prerelease,
    notes: latest.notes,
  };
}

function parseArgs(argv) {
  const args = {
    mode: 'verify',
    changelog: 'CHANGELOG.md',
    manifest: null,
    version: null,
    append: null,
    out: null,
    githubOutput: null,
  };

  for (let i = 0; i < argv.length; i++) {
    const token = argv[i];
    switch (token) {
      case '--verify':
      case '--detect':
      case '--notes':
        args.mode = token.slice(2);
        break;
      case '--changelog':
        args.changelog = argv[++i];
        break;
      case '--manifest':
        args.manifest = argv[++i];
        break;
      case '--version':
        args.version = argv[++i];
        break;
      case '--append':
        args.append = argv[++i];
        break;
      case '--out':
        args.out = argv[++i];
        break;
      case '--github-output':
        args.githubOutput = argv[++i];
        break;
      default:
        throw new Error(`Unknown argument: ${token}`);
    }
  }
  return args;
}

function main(argv) {
  const args = parseArgs(argv);

  if (args.mode === 'notes') {
    const { entries, latest } = parseChangelog(readFileSync(args.changelog, 'utf8'));
    const entry = args.version
      ? entries.find((item) => item.version === args.version)
      : latest;
    if (!entry) {
      throw new Error(
        args.version
          ? `Version "${args.version}" not found in ${args.changelog}.`
          : `No released version found in ${args.changelog}.`,
      );
    }

    let body = entry.notes;
    if (args.append) {
      let footer = readFileSync(args.append, 'utf8').trim();
      if (footer.includes('{{FFMPEG_TAG}}')) {
        const pin = readFileSync(new URL('./ffmpeg.sha256', import.meta.url), 'utf8').trim();
        const tags = pin.split(/\r?\n/).map(line => {
          const match = /^[a-f0-9]{64}  (ffmpeg-\d+\.\d+\.\d+-r\d+)-(?:win-(?:x64|arm64)\.zip|linux-(?:x64|arm64)\.tar\.gz)$/.exec(line);
          if (!match) throw new Error('Invalid archive in scripts/ffmpeg.sha256.');
          return match[1];
        });
        if (new Set(tags).size !== 1) throw new Error('Expected one pinned FFmpeg release.');
        footer = footer.replaceAll('{{FFMPEG_TAG}}', tags[0]);
      }
      if (footer) body = `${body}\n\n${footer}`;
    }
    body += '\n';

    if (args.out) {
      mkdirSync(dirname(resolve(args.out)), { recursive: true });
      writeFileSync(args.out, body, 'utf8');
    } else {
      process.stdout.write(body);
    }
    return;
  }

  const result = detectRelease({
    changelogPath: args.changelog,
    manifestPath: args.manifest,
  });

  if (args.mode === 'detect' && args.githubOutput) {
    appendFileSync(
      args.githubOutput,
      [
        `should_release=${result.shouldRelease}`,
        `version=${result.version}`,
        `tag=${result.tag}`,
        `prerelease=${result.prerelease}`,
      ].join('\n') + '\n',
      'utf8',
    );
  }

  const status = result.shouldRelease
    ? `ready to release ${result.tag}${result.prerelease ? ' (prerelease)' : ''}`
    : result.tag
      ? `${result.tag} already tagged, skipping release`
      : 'no released version found, skipping release';
  console.log(status);
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main(process.argv.slice(2));
}
