import { execFileSync } from 'node:child_process';
import { lstatSync, readFileSync, readlinkSync } from 'node:fs';
import { posix, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const self = new Set(['scripts/repo-guard.mjs', 'scripts/repo-guard.test.mjs']);
const readmes = new Set(['README.md', 'README.zh-CN.md']);
const declaration = /(?:source code of|forbidden:|do not use|never use)\s+(?:isharescreen|maccanvas)\b(?:,?\s+(?:and\s+|or\s+)?(?:isharescreen|maccanvas)\b)*(?![\w/])/gi;
const protocol = /\[[\p{L}\p{N} _.-]*\]\(https:\/\/github\.com\/renegadelink\/iShareScreen\/blob\/[\w.-]+\/docs\/apple_vnc_rfc\.md\)/gu;

function git(root, ...args) {
  return execFileSync('git', args, { cwd: root, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
}

export function validTitle(title) {
  return !/[\r\n]/.test(title) && (/^Merge (?:pull request |branch |branches |remote-tracking branch |tag |commit )\S/.test(title) ||
    /^Revert ".+"$/.test(title) ||
    /^(?:feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert)(?:\([^()\s]+\))?!?: \S.*$/.test(title));
}

// Mask prose examples without changing offsets or heading line numbers.
function withoutFences(markdown) {
  let fence;
  return markdown.split('\n').map(line => {
    const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
    if (fence) {
      if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) fence = null;
    } else if (marker) fence = marker[1];
    else return line;
    return ' '.repeat(line.length);
  }).join('\n');
}

const codeSpan = /(?<!`)(`+)(?!`)([\s\S]*?)(?<!`)\1(?!`)/g;

function headings(prose) {
  const used = new Set();
  const lines = prose.split('\n');
  for (let i = 0; i < lines.length; i++) {
    let heading = /^ {0,3}#{1,6}\s+(.+?)\s*$/.exec(lines[i])?.[1]?.replace(/\s+#+$/, '');
    if (!heading && i && /^ {0,3}(?:=+|-+)\s*$/.test(lines[i])) heading = lines[i - 1].trim();
    if (!heading) continue;
    const base = heading.replace(codeSpan, '$2').replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
      .replace(/(?<!\w)(_+)([^\n]+?)\1(?!\w)/g, '$2').replace(/<[^>]*>/g, '').trim().toLowerCase()
      .replace(/[^\p{L}\p{N}\p{M}_ -]/gu, '').replace(/ /g, '-');
    let slug = base;
    for (let n = 1; used.has(slug); n++) slug = base + '-' + n;
    used.add(slug);
  }
  return used;
}

function* links(prose) {
  const text = prose.replace(codeSpan, match => match.replace(/[^\n]/g, ' '));
  // A bare destination can contain balanced parentheses (e.g. API_(v2).md).
  let labels = 0;
  for (const match of text.matchAll(/\\.|\[|\](\(\s*)?/g)) {
    if (match[0] === '[') { labels++; continue; }
    if (match[0][0] !== ']' || !labels) continue;
    labels--;
    if (!match[1]) continue;
    const start = match.index + match[0].length;
    if (text[start] === '<') {
      const end = text.indexOf('>', start + 1);
      if (end >= 0) yield [text.slice(start + 1, end), start];
    } else {
      let end = start, depth = 0;
      for (; end < text.length && !/\s/.test(text[end]); end++) {
        if (text[end] === '\\' && end + 1 < text.length) { end++; continue; }
        if (text[end] === '(') depth++;
        if (text[end] === ')' && depth-- === 0) break;
      }
      yield [text.slice(start, end).replace(/\\([()])/g, '$1'), start];
    }
  }
  for (const tag of text.matchAll(/<(a|img)\b[^>]*>/gi)) {
    const attr = tag[1].toLowerCase() === 'a' ? 'href' : 'src';
    const match = new RegExp('\\s' + attr + '\\s*=\\s*(?:"([^"]*)"|\'([^\']*)\'|([^\\s>]+))', 'i').exec(tag[0]);
    if (match) yield [match[1] ?? match[2] ?? match[3], tag.index];
  }
}

function sourceChecks(file, source, report) {
  if (!self.has(file)) {
    source.split('\n').forEach((line, index) => {
      let allowed = line;
      if (readmes.has(file)) allowed = line.replace(protocol, '');
      if (file === 'AGENTS.md') allowed = line.replace(declaration, '');
      if (/maccanvas/i.test(readmes.has(file) ? line : allowed) || /isharescreen/i.test(allowed)) report(index + 1, 'forbidden implementation reference');
    });
  }
  if (!/^(src|tests)\//.test(file)) return;
  const violation = offset => report(source.slice(0, offset).split('\n').length, 'password argument or direct password output');
  for (const option of source.matchAll(/["']--password["']/gi)) violation(option.index);

  const readPassword = /GetEnvironmentVariable\s*\(\s*"ORCHARDSCREEN_PASSWORD"\s*\)/;
  const assignment = new RegExp('(\\w+)\\s*=\\s*(?:System\\.)?Environment\\.' + readPassword.source, 'g');
  const aliases = [...source.matchAll(assignment)].map(match => match[1]);
  const sink = /\b(?:Console\.(?:(?:Error|Out)\.)?Write(?:Line)?|(?:Debug|Trace)\.Write(?:Line)?|Log(?:Information|Debug|Error|Warning)?|ArgumentList\.Add|File\.(?:Write|Append)(?:All(?:Text|Bytes|Lines))?(?:Async)?)\s*\(([^;]*)/g;
  for (const call of source.matchAll(sink)) {
    const args = call[1];
    if (readPassword.test(args) || aliases.some(name =>
      new RegExp('(?:^|,)\\s*' + name + '!?\\s*[,)]|\\{\\s*' + name + '\\s*[:},]').test(args)))
      violation(call.index);
  }
}

export function checkRepo(root) {
  const tracked = new Set(git(root, 'ls-files', '-z').split('\0').filter(Boolean));
  const errors = [], documents = new Map(), anchors = new Map();
  for (const file of tracked) {
    const report = (line, message) => errors.push(file + ':' + line + ': ' + message);
    if (file.split('/').includes('.ref')) { report(1, 'tracked .ref path'); continue; }
    const path = resolve(root, file);
    const stat = lstatSync(path, { throwIfNoEntry: false });
    if (!stat) { report(1, 'tracked file missing'); continue; }
    const source = stat.isSymbolicLink() ? readlinkSync(path) : readFileSync(path, 'utf8');
    sourceChecks(file, source, report);
    if (!file.endsWith('.md')) continue;
    const prose = withoutFences(source.replace(/\r\n/g, '\n'));
    documents.set(file, prose);
    anchors.set(file, headings(prose));
  }

  function check(file, line, url) {
    if (/^(?:[a-z][a-z\d+.-]*:|\/\/)/i.test(url)) return;
    const hash = url.indexOf('#');
    let path, anchor;
    try {
      path = decodeURIComponent((hash < 0 ? url : url.slice(0, hash)).split('?')[0]);
      anchor = hash < 0 ? '' : decodeURIComponent(url.slice(hash + 1));
    } catch { errors.push(file + ':' + line + ': invalid URL encoding'); return; }
    const target = !path ? file : path.startsWith('/') ? posix.normalize(path).slice(1) : posix.join(posix.dirname(file), path);
    if (!tracked.has(target) || (anchor && anchors.has(target) && !anchors.get(target).has(anchor)))
      errors.push(file + ':' + line + ': missing link target ' + url);
  }
  for (const [file, prose] of documents) {
    for (const [url, offset] of links(prose)) check(file, prose.slice(0, offset).split('\n').length, url);
    if (file === 'CLAUDE.md' && prose.startsWith('@')) {
      const target = prose.slice(1).split(/\s/)[0];
      if (!tracked.has(posix.normalize(target))) errors.push('CLAUDE.md:1: missing import ' + target);
    }
  }
  return errors;
}

export function main(args, root = process.cwd()) {
  if (!args.length) return checkRepo(root);
  if (args.length !== 2) throw new Error('Expected --check-commit-title <title> or --check-commits <range>.');
  let titles;
  if (args[0] === '--check-commit-title') titles = [args[1]];
  else if (args[0] === '--check-commits') {
    titles = git(root, 'log', '-z', '--no-merges', '--format=%s', '--end-of-options', args[1], '--').split('\0').slice(0, -1);
  } else throw new Error('Unknown repo-guard mode.');
  return titles.filter(title => !validTitle(title)).map(title => 'Invalid commit title: ' + title);
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  for (const error of main(process.argv.slice(2))) { console.error(error); process.exitCode = 1; }
}
