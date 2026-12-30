import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(__dirname, '..');
const nodeModules = path.join(webRoot, 'node_modules');
const srcDir = path.join(webRoot, 'src');
const outDir = path.resolve(webRoot, '..', 'App', 'Assets', 'WebEditor');

const excludedNls = new Set([
  'nls.messages.de.js',
  'nls.messages.es.js',
  'nls.messages.fr.js',
  'nls.messages.it.js',
  'nls.messages.ja.js',
  'nls.messages.ko.js',
  'nls.messages.ru.js',
  'nls.messages.zh-tw.js'
]);

// Keep mainstream programming & config languages for syntax highlighting (~32 languages).
const keptBasicLanguages = new Set([
  'bat', 'c', 'cpp', 'csharp', 'css', 'dart', 'dockerfile', 'go', 'graphql',
  'html', 'ini', 'java', 'javascript', 'kotlin', 'less', 'lua', 'markdown',
  'objective-c', 'php', 'powershell', 'protobuf', 'python', 'r', 'ruby',
  'rust', 'scss', 'shell', 'sql', 'swift', 'typescript', 'xml', 'yaml'
]);

// Heavy compiler language services (~6.7 MB total) are replaced by lightweight no-op AMD stubs;
// syntax highlighting for TS/JS/CSS/HTML is still provided cleanly by vs/basic-languages/*.
const stubbedLanguageDirs = new Set(['typescript', 'css', 'html']);

function ensureExists(targetPath, label) {
  if (!fs.existsSync(targetPath)) {
    throw new Error(`Missing ${label}: ${targetPath}. Run 'npm ci' in GitX.Windows/WebEditor first.`);
  }
}

function copyRecursive(from, to, filterFn) {
  const stat = fs.statSync(from);
  if (stat.isDirectory()) {
    fs.mkdirSync(to, { recursive: true });
    for (const entry of fs.readdirSync(from)) {
      const srcChild = path.join(from, entry);
      if (filterFn && !filterFn(srcChild, entry)) continue;
      copyRecursive(srcChild, path.join(to, entry), filterFn);
    }
  } else {
    fs.mkdirSync(path.dirname(to), { recursive: true });
    fs.copyFileSync(from, to);
  }
}

const monacoVs = path.join(nodeModules, 'monaco-editor', 'min', 'vs');
const markedMin = path.join(nodeModules, 'marked', 'marked.min.js');
const purifyMin = path.join(nodeModules, 'dompurify', 'dist', 'purify.min.js');
const jsYamlMin = path.join(nodeModules, 'js-yaml', 'dist', 'js-yaml.min.js');

ensureExists(monacoVs, 'monaco-editor/min/vs');
ensureExists(path.join(monacoVs, 'loader.js'), 'monaco loader.js');
ensureExists(markedMin, 'marked.min.js');
ensureExists(purifyMin, 'purify.min.js');
ensureExists(jsYamlMin, 'js-yaml.min.js');
ensureExists(srcDir, 'WebEditor/src');

fs.rmSync(outDir, { recursive: true, force: true });
fs.mkdirSync(outDir, { recursive: true });

// 1. Copy pruned Monaco Editor (keep core editor, json worker, zh-cn NLS, and mainstream basic-languages)
const basicLangRoot = path.join(monacoVs, 'basic-languages');
const languageRoot = path.join(monacoVs, 'language');
copyRecursive(monacoVs, path.join(outDir, 'vs'), (fullPath, name) => {
  if (excludedNls.has(name)) return false;
  if (name.endsWith('.map')) return false;
  const relFromBasic = path.relative(basicLangRoot, fullPath);
  if (relFromBasic && !relFromBasic.startsWith('..')) {
    const topLang = relFromBasic.split(path.sep)[0];
    if (!keptBasicLanguages.has(topLang)) return false;
  }
  const relFromLang = path.relative(languageRoot, fullPath);
  if (relFromLang && !relFromLang.startsWith('..')) {
    const topLang = relFromLang.split(path.sep)[0];
    if (stubbedLanguageDirs.has(topLang)) return false;
  }
  return true;
});

// Provide lightweight no-op AMD mode stubs so Monaco never logs 404 when opening TS/JS/CSS/HTML files
const stubs = {
  'vs/language/typescript/tsMode.js':
    'define("vs/language/typescript/tsMode",[],function(){return{setupTypeScript:function(){},setupJavaScript:function(){}};});',
  'vs/language/css/cssMode.js':
    'define("vs/language/css/cssMode",[],function(){return{setupMode:function(){}};});',
  'vs/language/html/htmlMode.js':
    'define("vs/language/html/htmlMode",[],function(){return{setupMode:function(){}};});'
};
for (const [rel, code] of Object.entries(stubs)) {
  const target = path.join(outDir, rel);
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.writeFileSync(target, code, 'utf8');
}

// 2. Copy offline rich-preview vendor libraries
const vendorOut = path.join(outDir, 'vendor');
fs.mkdirSync(vendorOut, { recursive: true });
fs.copyFileSync(markedMin, path.join(vendorOut, 'marked.min.js'));
fs.copyFileSync(purifyMin, path.join(vendorOut, 'purify.min.js'));
fs.copyFileSync(jsYamlMin, path.join(vendorOut, 'js-yaml.min.js'));

// 3. Copy our editor shell & bridge sources
copyRecursive(srcDir, outDir);

// Verify critical outputs
for (const rel of [
  'index.html',
  'editor.js',
  'editor.css',
  'preview.js',
  'preview.css',
  'vs/loader.js',
  'vs/editor/editor.main.js',
  'vs/base/worker/workerMain.js',
  'vs/language/json/jsonMode.js',
  'vs/language/typescript/tsMode.js',
  'vs/basic-languages/typescript/typescript.js',
  'vendor/marked.min.js',
  'vendor/purify.min.js',
  'vendor/js-yaml.min.js'
]) {
  ensureExists(path.join(outDir, rel), `bundled asset ${rel}`);
}

console.log(`Prepared compact offline WebEditor assets at ${outDir}`);
