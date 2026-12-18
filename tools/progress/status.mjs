#!/usr/bin/env node
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const planPath = resolve(root, 'docs/progress/plan.json');
const outputPath = resolve(root, 'PROGRESS.md');
const writeMode = process.argv.includes('--write');
const strictMode = process.argv.includes('--strict');
const checkMode = process.argv.includes('--check');

const plan = JSON.parse(stripBom(readFileSync(planPath, 'utf8')));

function fail(message) {
  console.error(`plan.json 校验失败: ${message}`);
  process.exit(1);
}

const validStatuses = new Set(['done', 'partial', 'todo']);
const validScopes = new Set(['current', 'future']);
const trackIds = new Set();
const itemIds = new Set();
for (const track of plan.tracks ?? []) {
  if (!track.id || trackIds.has(track.id)) fail(`track id 缺失或重复: ${track.id}`);
  trackIds.add(track.id);
  for (const item of track.items ?? []) {
    if (!item.id || itemIds.has(item.id)) fail(`item id 缺失或重复: ${track.id}/${item.id}`);
    itemIds.add(item.id);
    if (!validStatuses.has(item.status)) fail(`${item.id} 状态非法: ${item.status}`);
    if (item.scope !== undefined && !validScopes.has(item.scope)) fail(`${item.id} scope 非法: ${item.scope}`);
    if (item.status === 'done' && (item.evidence ?? []).length === 0) {
      fail(`${item.id} 标记 done 但未绑定证据`);
    }
  }
}
const git = (...args) =>
  execFileSync('git', args, { cwd: root, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 }).trim();

const gitLog = git('log', '--format=%h%x09%s');
const [headHash, headSubject] = git('log', '-1', '--format=%h%x09%s').split('\t');
const branch = git('rev-parse', '--abbrev-ref', 'HEAD');
const dirtyCount = git('status', '--porcelain').split('\n').filter(Boolean).length;
const generatedAt = formatLocalTime(new Date());

function formatLocalTime(date) {
  const pad = (value) => String(value).padStart(2, '0');
  const offsetMinutes = -date.getTimezoneOffset();
  const sign = offsetMinutes >= 0 ? '+' : '-';
  const offset = `${sign}${pad(Math.floor(Math.abs(offsetMinutes) / 60))}:${pad(Math.abs(offsetMinutes) % 60)}`;
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())} ${offset}`;
}

const fileCache = new Map();
function readRepoFile(relativePath) {
  if (!fileCache.has(relativePath)) {
    const absolute = resolve(root, relativePath);
    fileCache.set(relativePath, existsSync(absolute) ? stripBom(readFileSync(absolute, 'utf8')) : null);
  }
  return fileCache.get(relativePath);
}

function stripBom(text) {
  return text.charCodeAt(0) === 0xfeff ? text.slice(1) : text;
}

function matches(relativePath, pattern, flags = 'm') {
  const content = readRepoFile(relativePath);
  if (content === null) return { ok: false, error: `文件不存在: ${relativePath}` };
  return new RegExp(pattern, flags).test(content)
    ? { ok: true, error: '' }
    : { ok: false, error: `${relativePath} 未匹配 /${pattern}/` };
}

function evaluateEvidence(evidence) {
  switch (evidence.type) {
    case 'file': {
      const exists = existsSync(resolve(root, evidence.path)) || (writeMode && evidence.path === 'PROGRESS.md');
      return { ok: exists, error: exists ? '' : `文件不存在: ${evidence.path}` };
    }
    case 'contains': {
      const result = matches(evidence.path, evidence.pattern, evidence.flags);
      return result.ok ? result : { ok: false, error: result.error };
    }
    case 'notContains': {
      const content = readRepoFile(evidence.path);
      if (content === null) return { ok: false, error: `文件不存在: ${evidence.path}` };
      return new RegExp(evidence.pattern, evidence.flags ?? 'm').test(content)
        ? { ok: false, error: `${evidence.path} 意外匹配 /${evidence.pattern}/` }
        : { ok: true, error: '' };
    }
    case 'git': {
      const regex = new RegExp(evidence.pattern, evidence.flags ?? 'm');
      const matched = gitLog.split('\n').some((line) => {
        const tab = line.indexOf('\t');
        return regex.test(tab === -1 ? line : line.slice(tab + 1));
      });
      return matched
        ? { ok: true, error: '' }
        : { ok: false, error: `git 历史无匹配 /${evidence.pattern}/` };
    }
    default:
      return { ok: false, error: `未知证据类型: ${evidence.type}` };
  }
}

const STATUS = {
  done: { icon: '✅', label: '完成', point: 1 },
  partial: { icon: '◐', label: '部分', point: 0.5 },
  todo: { icon: '⬜', label: '未开始', point: 0 }
};

const warnings = [];
const tracks = plan.tracks.map((track) => {
  const items = track.items.map((item) => {
    const evidence = (item.evidence ?? []).map((entry) => ({
      entry,
      result: evaluateEvidence(entry)
    }));
    const passed = evidence.filter((entry) => entry.result.ok).length;
    const total = evidence.length;
    const failures = evidence.filter((entry) => !entry.result.ok).map((entry) => entry.result.error);
    let drift = false;

    if (item.status === 'done') {
      if (total === 0) {
        warnings.push(`${track.id}/${item.id} 标记完成但未绑定证据`);
      } else if (failures.length > 0) {
        drift = true;
        warnings.push(`${track.id}/${item.id} 标记完成但证据失败: ${failures.join('；')}`);
      }
    } else if (item.status === 'partial' && total > 0 && passed === 0) {
      warnings.push(`${track.id}/${item.id} 标记部分但所有证据均未通过，请复核`);
    } else if (item.status === 'todo' && total > 0 && passed === total) {
      warnings.push(`${track.id}/${item.id} 标记未开始但证据全部通过，可能已完成`);
    }

    return { ...item, evidence, passed, total, drift };
  });

  const scorable = (item) => !item.optional;
  const current = items.filter((item) => scorable(item) && item.scope !== 'future');
  const all = items.filter(scorable);
  const summarize = (list) => ({
    score: list.reduce((sum, item) => sum + STATUS[item.status].point, 0),
    total: list.length
  });

  return { ...track, items, current: summarize(current), all: summarize(all) };
});

const currentTotal = tracks.reduce(
  (acc, track) => ({ score: acc.score + track.current.score, total: acc.total + track.current.total }),
  { score: 0, total: 0 }
);
const allTotal = tracks.reduce(
  (acc, track) => ({ score: acc.score + track.all.score, total: acc.total + track.all.total }),
  { score: 0, total: 0 }
);

const percent = (score, total) => (total === 0 ? '0%' : `${((score / total) * 100).toFixed(1).replace(/\.0$/, '')}%`);
const statusText = (item) => (item.drift ? '⚠️ 证据不符' : `${STATUS[item.status].icon} ${STATUS[item.status].label}`);
const evidenceText = (item) => (item.total === 0 ? '—' : `${item.passed}/${item.total}`);

function printConsole() {
  console.log(`${plan.title}（${generatedAt}）`);
  console.log(`分支 ${branch} · HEAD ${headHash} · 工作树 ${dirtyCount} 个变更`);
  console.log(`HEAD 提交：${headSubject}`);
  console.log('');
  console.log(`当前里程碑  ${percent(currentTotal.score, currentTotal.total)}  (${currentTotal.score}/${currentTotal.total})`);
  console.log(`全路线图    ${percent(allTotal.score, allTotal.total)}  (${allTotal.score}/${allTotal.total})`);
  console.log('');
  for (const track of tracks) {
    console.log(`[${track.title}] 当前 ${track.current.score}/${track.current.total} · 全量 ${track.all.score}/${track.all.total}`);
    for (const item of track.items) {
      const optional = item.optional ? '（可选）' : '';
      console.log(`  ${statusText(item)}  ${item.title}${optional}  证据 ${evidenceText(item)}`);
      if (item.drift) {
        for (const entry of item.evidence.filter((x) => !x.result.ok)) console.log(`      - ${entry.result.error}`);
      }
    }
  }
  console.log('');
  if (warnings.length === 0) {
    console.log('漂移告警：无');
  } else {
    console.log(`漂移告警：${warnings.length}`);
    for (const warning of warnings) console.log(`  - ${warning}`);
  }
  console.log('');
  const nextUp = tracks.flatMap((track) =>
    track.items
      .filter((item) => !item.optional && item.scope !== 'future' && item.status !== 'done')
      .map((item) => `  - [${track.title}] ${item.title}${item.status === 'partial' ? '（部分完成）' : ''}${item.note ? `：${item.note}` : ''}`)
  );
  console.log(nextUp.length === 0 ? '当前里程碑无未完成项。' : `当前里程碑待办（${nextUp.length}）：`);
  for (const line of nextUp) console.log(line);
}

function renderMarkdown() {
  const lines = [];
  lines.push(`# ${plan.title}`);
  lines.push('');
  lines.push('> 本文件由 `docs/progress/plan.json` 自动生成，请勿手工修改。');
  lines.push(`> 生成时间：${generatedAt} · 分支 \`${branch}\` · HEAD \`${headHash}\` ${headSubject} · 工作树 ${dirtyCount} 个变更（含本看板生成文件）`);
  lines.push('> 重新生成：`node tools/progress/status.mjs --write`');
  lines.push('');
  lines.push('## 总览');
  lines.push('');
  lines.push('| 范围 | 完成度 | 完成 | 部分 | 未开始 | 计分项数 |');
  lines.push('| --- | --- | --- | --- | --- | --- |');
  lines.push(summaryRow('当前里程碑', currentTotal, tracks.flatMap((t) => t.items).filter((i) => !i.optional && i.scope !== 'future')));
  lines.push(summaryRow('全路线图', allTotal, tracks.flatMap((t) => t.items).filter((i) => !i.optional)));
  lines.push('');
  lines.push('口径：完成 = 1 分，部分 = 0.5 分，未开始 = 0 分；可选项目不计入分母。当前里程碑只统计已排期项，全路线图包含进程内运行时之外的后续能力。');
  lines.push('');
  lines.push('## 漂移告警');
  lines.push('');
  if (warnings.length === 0) {
    lines.push('无。所有「完成」项的证据均已通过扫描。');
  } else {
    for (const warning of warnings) lines.push(`- ${warning}`);
  }
  lines.push('');

  for (const track of tracks) {
    lines.push(`## ${track.title}`);
    lines.push('');
    lines.push(`当前里程碑 ${track.current.score}/${track.current.total} · 全量 ${track.all.score}/${track.all.total}`);
    lines.push('');
    lines.push('| 状态 | 清单项 | 证据 | 备注 |');
    lines.push('| --- | --- | --- | --- |');
    for (const item of track.items) {
      const title = item.optional ? `${item.title}（可选）` : item.title;
      lines.push(`| ${statusText(item)} | ${title} | ${evidenceText(item)} | ${item.note ?? ''} |`);
    }
    lines.push('');
  }

  const nextUp = tracks.flatMap((track) =>
    track.items
      .filter((item) => !item.optional && item.scope !== 'future' && item.status !== 'done')
      .map((item) => `- [ ] **[${track.title}]** ${item.title}${item.status === 'partial' ? '（部分完成）' : ''}${item.note ? ` — ${item.note}` : ''}`)
  );
  lines.push('## 当前里程碑待办');
  lines.push('');
  lines.push(...(nextUp.length === 0 ? ['无，当前里程碑已全部完成。'] : nextUp));
  lines.push('');

  const future = tracks.flatMap((track) =>
    track.items
      .filter((item) => !item.optional && item.scope === 'future' && item.status !== 'done')
      .map((item) => `- [ ] **[${track.title}]** ${item.title}${item.note ? ` — ${item.note}` : ''}`)
  );
  lines.push('## 未排期的后续能力');
  lines.push('');
  lines.push(...(future.length === 0 ? ['无。'] : future));
  lines.push('');
  lines.push('## 维护规则');
  lines.push('');
  lines.push('1. 每个阶段提交时更新 `docs/progress/plan.json`：状态、证据路径/符号、提交主题。');
  lines.push('2. 运行 `node tools/progress/status.mjs --write` 重新生成看板；提交前确认漂移告警为空。');
  lines.push('3. 状态只允许 `done` / `partial` / `todo`；`done` 必须绑定至少一条证据，证据不通过即视为漂移。');
  lines.push('4. 未实现能力保持 `future`，不得因为文档写了设计稿而标为已完成。');
  lines.push('');
  return lines.join('\n');
}

function summaryRow(label, totals, items) {
  const count = (status) => items.filter((item) => item.status === status).length;
  return `| ${label} | ${percent(totals.score, totals.total)} | ${count('done')} | ${count('partial')} | ${count('todo')} | ${totals.total} |`;
}

printConsole();

if (writeMode && checkMode) {
  console.error('--write 与 --check 不能同时使用：--write 会先覆盖看板再比对，掩盖陈旧状态。');
  process.exit(1);
}

if (writeMode) {
  writeFileSync(outputPath, renderMarkdown(), 'utf8');
  console.log('');
  console.log(`已写入 ${outputPath}`);
}

if (checkMode) {
  // 生成时间、HEAD 与工作树计数每次都会变，比对时剔除该行，只校验内容是否过期。
  const normalize = (markdown) =>
    markdown
      .replace(/\r\n/g, '\n')
      .split('\n')
      .filter((line) => !line.startsWith('> 生成时间：'))
      .join('\n');
  if (!existsSync(outputPath)) {
    console.error(`PROGRESS.md 不存在，请运行 node tools/progress/status.mjs --write`);
    process.exitCode = 1;
  } else if (normalize(stripBom(readFileSync(outputPath, 'utf8'))) !== normalize(renderMarkdown())) {
    console.error('PROGRESS.md 与 plan.json 渲染结果不一致，请运行 node tools/progress/status.mjs --write');
    process.exitCode = 1;
  } else {
    console.log('');
    console.log('PROGRESS.md 与 plan.json 渲染结果一致。');
  }
}

if (strictMode && warnings.length > 0) process.exitCode = 1;
