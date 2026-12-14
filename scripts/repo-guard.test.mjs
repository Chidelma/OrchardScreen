import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkRepo, main, validTitle } from './repo-guard.mjs';

function fixture(t, files) {
  const root = mkdtempSync(join(tmpdir(), 'repo-guard-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', ['-c', 'user.name=Fixture', '-c', 'user.email=test@example.invalid',
    '-c', 'commit.gpgsign=false', ...args], { cwd: root, stdio: 'pipe' });
  git('init', '-q');
  for (const [file, contents] of Object.entries(files)) {
    mkdirSync(join(root, dirname(file)), { recursive: true });
    writeFileSync(join(root, file), contents);
  }
  git('add', '-f', '.');
  return { root, git };
}

const rfc = '[protocol](https://github.com/renegadelink/iShareScreen/blob/main/docs/apple_vnc_rfc.md)';
test('only rule files and the README protocol link are exempt', t => {
  const { root } = fixture(t, {
    'AGENTS.md': 'Forbidden: MacCanvas, iShareScreen', 'scripts/repo-guard.mjs': 'MacCanvas',
    'scripts/repo-guard.test.mjs': 'iShareScreen', 'README.md': rfc, 'README.zh-CN.md': rfc.replace('protocol', 'iShareScreen protocol'),
    'src/Login.cs': 'Console.WriteLine("ORCHARDSCREEN_PASSWORD is missing");',
  });
  assert.deepEqual(checkRepo(root), []);
  writeFileSync(join(root, 'README.md'), rfc + ' [src](https://github.com/x/isharescreen/src/file)');
  assert.match(checkRepo(root).join('\n'), /README.md:1: forbidden/);
  writeFileSync(join(root, 'AGENTS.md'), 'Source code of iShareScreen, MacCanvas is forbidden.\nSee https://example.invalid/iShareScreen/src');
  assert.match(checkRepo(root).join('\n'), /AGENTS.md:2: forbidden/);
});

test('rejects tracked references and credentials in code, with file and line only', t => {
  const { root } = fixture(t, {
    '.ref/doc.txt': '', 'nested/.ref/x': '', 'image.bin': Buffer.from('\0mAcCaNvAs\0'),
    'docs/policy.md': rfc, 'README.md': 'MACCANVAS', 'src/Login.cs': 'case "--password":',
    'tests/F.cs': 'Console.Error.WriteLine(\n Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD"));',
    'src/Print.cs': 'var secret = Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD"); Console.WriteLine(secret);',
    'tests/Arg.cs': 'p.ArgumentList.Add(Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD"));',
    'src/L.cs': 'Log($"password={Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD")}");',
    'src/Disk.cs': 'var secret = Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD"); File.WriteAllText("out.txt", secret);',
  });
  const errors = checkRepo(root);
  assert.equal(errors.length, 11, errors.join('\n'));
  for (const file of ['.ref/doc.txt', 'nested/.ref/x', 'image.bin', 'docs/policy.md', 'README.md', 'src/Login.cs', 'tests/F.cs', 'src/Print.cs', 'tests/Arg.cs', 'src/L.cs', 'src/Disk.cs'])
    assert.ok(errors.some(e => e.startsWith(file + ':1:')), file);
});

test('desktop markup keeps display text in resources, including element content', t => {
  const win = 'src/OrchardScreen.Windows/Views/Launcher.xaml';
  const linux = 'src/OrchardScreen.Linux/App.axaml';
  const attributes = ['Text', 'Content', 'Header', 'Title', 'PlaceholderText', 'Description', 'Message',
    'PrimaryButtonText', 'CloseButtonText', 'ToolTipService.ToolTip', 'ToolTip.Tip', 'AutomationProperties.Name',
    'DragUIOverride.Caption'];
  const { root } = fixture(t, {
    [win]: attributes.map(name => '<Control ' + name + '="Close" />').join('\n'),
    [linux]: ['<Run>名前</Run>', '<TextBlock FontSize="12">Last connected</TextBlock>',
      '<ComboBoxItem>Fit</ComboBoxItem>', "<Button Content = 'OK' />"].join('\n'),
  });
  const errors = checkRepo(root);
  assert.equal(errors.length, attributes.length + 4, errors.join('\n'));
  assert.ok(errors.includes(win + ':2: literal UI text; use Strings resources'));
  assert.ok(errors.includes(linux + ':4: literal UI text; use Strings resources'));
  writeFileSync(join(root, win), [
    '<Window Title="OrchardScreen">', '<!-- <Run>Example</Run> -->',
    '<NavigationViewItem Tag="All" Content="{x:Bind res:Strings.LauncherAll}" />',
    '<MenuFlyoutItem Text="{x:Bind res:Strings.CommonCancel}" Tag="Recent" KeyboardAcceleratorTextOverride="Ctrl+X" />',
    '<TextBlock Text="&#x2026;" />', '</Window>',
  ].join('\n'));
  writeFileSync(join(root, linux), '<Button Content="{x:Static res:Strings.CommonCancel}"><TextBlock Text="{Binding Title}" /></Button>');
  assert.deepEqual(checkRepo(root), []);
});

test('desktop controls reject literal element text in XAML and AXAML', t => {
  const files = ['src/OrchardScreen.Windows/Launcher.xaml', 'src/OrchardScreen.Linux/Launcher.axaml'];
  const controls = [
    '<Button>Disconnect</Button>', '<ToggleButton>Fit</ToggleButton>', '<HyperlinkButton>Help</HyperlinkButton>',
    '<CheckBox>Remember</CheckBox>', '<RadioButton>Default</RadioButton>', '<MenuItem>Edit</MenuItem>',
    '<MenuFlyoutItem>Forget</MenuFlyoutItem>', '<NavigationViewItem>Nearby</NavigationViewItem>',
    '<ListBoxItem>Recent</ListBoxItem>', '<SelectableTextBlock>Disconnected</SelectableTextBlock>',
  ];
  const { root } = fixture(t, Object.fromEntries(files.map(file => [file, controls.join('\n')])));
  const errors = checkRepo(root);
  for (const file of files) assert.equal(errors.filter(e => e.startsWith(file + ':')).length, controls.length);
});

test('UI literals include one-word labels, both conditional branches and clipboard notices', t => {
  const file = 'src/OrchardScreen.Linux/Viewer/ViewerWindow.axaml.cs';
  const { root } = fixture(t, {
    [file]: [
      'disconnectItem = new() { Header = "Disconnect" };',
      'DialogBusyText.Text = "Connecting…";',
      'CloseButton.Content = reconnecting ? "Cancel" : "Close";',
      'notice("Clipboard not synced: the Mac offered this image only as TIFF.");',
      'ToolTip.SetTip(item, "Fit");',
      'ShowNotice($"Copied {count}");',
    ].join('\n'),
  });
  assert.deepEqual(checkRepo(root), [1, 2, 3, 3, 4, 5, 6].map(line => file + ':' + line + ': literal UI text; use Strings resources'));
  writeFileSync(join(root, file), [
    'Title = $"{host.DisplayName} — OrchardScreen";',
    'VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetName().Version}";',
    'NearbyCount.Text = count > 0 ? $"{nearby.Count:N0}" : "";',
    'box.Text = $"{when.ToString("t", culture)}";',
    'box.Text = "{0:N0} / {1:N0}";', 'notice($"({error.Message})");',
    'item.InputGesture = KeyGesture.Parse("Ctrl+Alt+Shift+F");',
    'Trace.WriteLine("Clipboard not synced");', 'item.Tag = "All";',
  ].join('\n'));
  assert.deepEqual(checkRepo(root), []);
});

test('desktop UI calls and property assignments flag direct English phrases', t => {
  const win = 'src/OrchardScreen.Windows/Viewer/ViewerWindow.xaml.cs';
  const linux = 'src/OrchardScreen.Linux/Views/Dialog.cs';
  const viewer = 'src/OrchardScreen.Desktop/Launcher/LauncherForm.cs';
  const calls = ['ShowNotice', 'ShowError', 'ShowDialogError', 'ShowEnded', 'Remote.StopDesktopPointer'];
  const properties = ['box.Text', 'box.Content', 'box.Header', 'box.Title', 'box.Message', 'drag.Caption',
    'PrimaryButtonText', 'CloseButtonText'];
  const { root } = fixture(t, {
    [win]: calls.map(name => name + '($"Could not connect to {name}");').join('\n'),
    [linux]: ['ConfirmDialog.Show(this, Strings.Title,\n "Delete this Mac?", Strings.CommonForget);',
      'ToolTip.SetTip(item, narrow ? "Add a Mac" : null);', 'ToolTipService.SetToolTip(item, "Copy summary");'].join('\n'),
    [viewer]: properties.map(name => name + ' = "Last connected";').join('\n'),
    'src/OrchardScreen.Cli/App.cs': 'ShowError("Connection failed");',
    'src/OrchardScreen.Diagnostics/MetricsFormatter.cs': 'summary.Text = "Video latency";',
    'tests/OrchardScreen.Windows.Tests/Form.cs': 'box.Text = "Example text";',
  });
  const errors = checkRepo(root);
  assert.equal(errors.length, calls.length + properties.length + 3, errors.join('\n'));
  assert.ok(errors.includes(linux + ':2: literal UI text; use Strings resources'));
  writeFileSync(join(root, win), [
    '// ShowError("Connection failed");', 'ShowNotice(Errors.Describe("internal failure"));',
    'if (box.Text == "example value") ShowNotice(Strings.ViewerCopied);',
    'Trace.WriteLine("Connection failed");', 'box.Title = "OrchardScreen";',
  ].join('\n'));
  writeFileSync(join(root, linux), 'ToolTip.SetTip(item, Strings.ViewerFit);');
  writeFileSync(join(root, viewer), 'new Button { Content = Strings.CommonCancel, Tag = "internal tag" };');
  assert.deepEqual(checkRepo(root), []);
});

test('relative Markdown, HTML, imports and duplicate heading anchors', t => {
  const { root } = fixture(t, {
    'CLAUDE.md': '@rules.md', 'rules.md': '# 标题!\n# 标题!\n## The `API` (v2)\nSetext\n---',
    'a/pic (x).png': '',
    'a/guide.md': [
      '[link](../rules.md#标题-1) [encoded](../rules.md#%E6%A0%87%E9%A2%98)',
      '<a href="../rules.md#the-api-v2">x</a> <img src="pic%20(x).png">',
      '[title](../rules.md#setext "go") ![pic](<pic (x).png>)',
      '[web](https://example.invalid) [mail](mailto:someone) [custom](foo:bar)',
      '``[bad](missing) `x` ``', '````md', '```', '[example](absent)', '````',
      '~~~', '<img src="absent">', '~~~',
    ].join('\n'),
  });
  assert.deepEqual(checkRepo(root), []);
  writeFileSync(join(root, 'CLAUDE.md'), '@missing');
  writeFileSync(join(root, 'a/guide.md'), '[x](absent) [x](../rules.md#标题-2) <img src="bad"> <a href=gone>x</a> [x](#nope) [x](%zz) [![ok](pic%20(x).png)](missing-outer)');
  const errors = checkRepo(root);
  assert.equal(errors.length, 8, errors.join('\n'));
  assert.match(errors.join('\n'), /missing import/);
});

test('commit title modes cover scopes, breaking changes, merges, reverts and ranges', t => {
  for (const type of ['feat','fix','docs','style','refactor','perf','test','build','ci','chore','revert'])
    assert.ok(validTitle(type + ': subject'));
  for (const title of ['fix(io)!: change', 'feat!: change', 'Revert "old"', 'Merge pull request #1 from x'])
    assert.deepEqual(main(['--check-commit-title', title]), []);
  for (const title of ['wip', 'feat(): x', 'bug: fix', 'fix: ', 'fix:x', 'fix: x\nbad'])
    assert.equal(main(['--check-commit-title', title]).length, 1);
  const { root, git } = fixture(t, { f: 'fixture' });
  git('commit', '-qm', 'chore: first');
  git('commit', '--allow-empty', '-qm', 'bad title');
  git('commit', '--allow-empty', '-qm', 'fix(io): last');
  assert.deepEqual(main(['--check-commits', 'HEAD~2..HEAD'], root), ['Invalid commit title: bad title']);
  assert.deepEqual(main(['--check-commits', 'HEAD~1..HEAD'], root), []);
});

test('CLI exit status reflects tracked-file, link and commit-title failures', t => {
  const { root } = fixture(t, { 'README.md': '[local](tracked)', tracked: 'ok' });
  const script = fileURLToPath(new URL('./repo-guard.mjs', import.meta.url));
  const run = (...args) => spawnSync(process.execPath, [script, ...args], { cwd: root, encoding: 'utf8' });
  writeFileSync(join(root, 'untracked.md'), 'MacCanvas');
  assert.equal(run().status, 0);
  writeFileSync(join(root, 'README.md'), '[untracked](untracked.md) [missing](tracked)');
  rmSync(join(root, 'tracked'));
  const failure = run();
  assert.equal(failure.status, 1);
  assert.match(failure.stderr, /missing link target untracked.md/);
  assert.match(failure.stderr, /tracked file missing/);
  assert.equal(run('--check-commit-title', 'ci: run checks').status, 0);
  assert.equal(run('--check-commit-title', 'bad').status, 1);
  assert.equal(run('--check-commits', 'unknown..HEAD').status, 1);
});
