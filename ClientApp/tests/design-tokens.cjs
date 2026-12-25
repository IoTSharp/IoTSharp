// 前端源码契约测试。检查 Vue 样式块、模板内联样式、共享 SCSS 与 CSS，不执行项目源码。
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '../src');
const source = 'theme/iotsharp-tokens.scss';
const read = (rel) => {
	const file = path.join(root, rel);
	if (fs.statSync(file).size > 2 * 1024 * 1024) throw Error('源码超出检查上限 ' + rel);
	return fs.readFileSync(file, 'utf8');
};
const tokens = read(source);
const definitions = new Set(Array.from(tokens.matchAll(/(--iotsharp-[\w-]+)\s*:/g), (m) => m[1]));
const deadline = Date.now() + 15000;
let scanned = 0,
	visited = 0,
	rules = 0;
const errors = [];
function guard() {
	if (++visited > 120000 || Date.now() > deadline) throw Error('设计检查超出单批上限');
}
function verify(file, content) {
	const problems = [];
	const flag = (i, reason) => {
		if (problems.length < 24) problems.push(file + ':' + content.slice(0, i).split('\n').length + ' ' + reason);
	};
	const clean = content.replace(/\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->|^[ \t]*\/\/[^\n]*/gm, (m) => m.replace(/[^\n]/g, ' '));
	for (const m of clean.matchAll(/var\(\s*(--iotsharp-[\w-]+)\s*[,)]/g)) {
		guard();
		if (!definitions.has(m[1])) flag(m.index, '未定义的设计令牌 ' + m[1]);
	}
	if (file === source) return problems;
	function declarations(text, offset) {
		const properties =
			/(?:^|[;{\s])((?:margin|padding)(?:-[\w-]+)?|(?:grid-)?(?:row-|column-)?gap|border(?:-[\w-]+)?-radius|font(?:-size)?|line-height|flex(?:-basis)?|grid-template-(?:columns|rows)|(?:max-|min-)?(?:width|height|block-size|inline-size)|--[\w-]+(?:padding|width|height|size|gap))\s*:\s*([^;{}\n]+)/gim;
		for (const m of text.matchAll(properties)) {
			guard();
			rules++;
			const value = m[2].replace(/var\(\s*--[\w-]+\s*\)/g, '');
			if (
				/(?:^|[^\w.])(?:\d*\.)?\d+(?:px|rem|em|pt)\b/i.test(value) ||
				(/^(?:padding|margin|font|.*gap|border)/i.test(m[1]) && /\d(?:%|v[hw]|vmin|vmax)\b/.test(value))
			)
				flag(offset + m.index, m[1] + ' 必须引用令牌');
		}
		for (const m of text.matchAll(/--iotsharp-(?:space|gap|size|font|radius|control|page|tool|touch|nav-width|metric-columns)[\w-]*\s*:/g)) {
			guard();
			flag(offset + m.index, '禁止局部重新定义共享尺寸 ' + m[0]);
		}
	}
	if (file.endsWith('.vue')) {
		for (const m of clean.matchAll(/<style\b[^>]*>([\s\S]*?)<\/style>/gi)) {
			guard();
			declarations(m[1], m.index + m[0].indexOf('>') + 1);
		}
		for (const m of clean.matchAll(/\s(:?)style\s*=\s*(["'])([\s\S]*?)\2/gi)) {
			guard();
			if (!m[1]) declarations(m[3], m.index);
			else if (
				/\b(?:width|height|(?:min|max)(?:Height|Width)|gap|fontSize|padding\w*|margin\w*|borderRadius)\s*:\s*(?:['\x60"]\s*[-+.\d]+(?:px|r?em)|[1-9]\d*(?:[,}\s]|$))/i.test(
					m[3]
				)
			)
				flag(m.index, '绑定样式中的固定尺寸必须引用令牌');
		}
		for (const m of clean.matchAll(/\b(?:class|:class)=["'][^"'\n]*(?:gap|m[trblxy]?|p[trblxy]?|rounded|text|[wh])-\[[.\d]+(?:px|r?em)\]/g)) {
			guard();
			flag(m.index, '禁止任意值工具类');
		}
	} else declarations(clean, 0);
	return problems;
}
function scan(dir, depth = 0) {
	guard();
	if (depth > 15) throw Error('前端源码目录过深');
	const entries = fs.readdirSync(path.join(root, dir), { withFileTypes: true });
	if (entries.length > 1500) throw Error('目录超出检查上限');
	for (const entry of entries) {
		guard();
		const rel = dir ? dir + '/' + entry.name : entry.name;
		if (entry.isSymbolicLink()) throw Error('请确认源码链接 ' + rel);
		if (entry.isDirectory()) scan(rel, depth + 1);
		else if (/\.(vue|scss|css)$/.test(rel)) {
			if (++scanned > 700) throw Error('源码超出检查上限');
			errors.push(...verify(rel, read(rel)));
		}
	}
}
// 反例防止正则变更使检查悄然失效。
for (const css of [
	'margin-block: 3px',
	'padding:0 1rem',
	'gap: 11px',
	'border-radius: 9px',
	'font-size:15px',
	'min-height: 41px',
	'width:calc(100% - 2px)',
	'font-size:var(--iotsharp-not-registered)',
]) {
	assert.ok(verify('bad.vue', '<style>.check { ' + css + '; }</style>').length);
}
assert.ok(verify('inline.vue', '<div style="padding: 8px"/>').length);
assert.ok(verify('bound.vue', '<div :style="{ fontSize: 17 }"/>').length);
assert.deepEqual(verify('good.vue', '<style>.check{ padding:0 var(--iotsharp-space-12); width:100%; }</style>'), []);
if (process.argv.includes('--self-test')) console.log('design tokens: self-test passed');
else {
	scan('');
	assert(scanned > 0 && definitions.size > 0);
	console.log('design tokens:', scanned, 'files,', definitions.size, 'tokens,', rules, 'declarations,', errors.length, 'violations');
	if (errors.length) {
		console.error(errors.slice(0, 48).join('\n'));
		process.exitCode = 1;
	}
}
