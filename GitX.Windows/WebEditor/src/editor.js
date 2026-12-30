(function () {
  'use strict';

  const HOST_ORIGIN = 'https://gitx.editor.local/';
  const workspaceEl = document.getElementById('workspace');
  const monacoRoot = document.getElementById('monaco-root');
  const previewToolbar = document.getElementById('preview-toolbar');
  const previewContent = document.getElementById('preview-content');
  const emptyStateEl = document.getElementById('empty-state');
  const splitResizer = document.getElementById('split-resizer');
  const editorPane = document.getElementById('editor-pane');
  const previewPane = document.getElementById('preview-pane');

  let monacoReady = false;
  let codeEditor = null;
  let diffEditor = null;
  let activeKind = 'empty'; // 'empty' | 'code' | 'diff'
  let currentPreviewMode = 'code'; // 'code' | 'split' | 'preview'
  let currentPreviewKind = null;
  let currentFilePath = '';
  let currentRepoFileDir = '';
  let currentOriginalBaseline = null;
  let currentReadOnly = true;
  let savedVersionId = 1;
  let lastReportedDirty = false;
  let gutterDecorationIds = [];
  let conflictDecorationIds = [];
  let previewDebounce = null;
  let gutterDebounce = null;
  let splitRatio = 0.5;
  let pendingMessages = [];

  const settings = {
    theme: 'light',
    isZh: true,
    fontSize: 12.5,
    lineHeight: 20,
    wordWrap: false,
    renderWhitespace: 'none',
    minimap: false,
    ignoreTrimWhitespace: false,
    hideUnchangedRegions: false
  };

  function post(type, payload) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(JSON.stringify({ type, ...(payload || {}) }));
    }
  }

  function defineGitXThemes() {
    monaco.editor.defineTheme('gitx-light', {
      base: 'vs',
      inherit: true,
      rules: [],
      colors: {
        'editor.background': '#ffffff',
        'editor.foreground': '#181c26',
        'editorLineNumber.foreground': '#9ca3af',
        'editorLineNumber.activeForeground': '#3b82f6',
        'editor.selectionBackground': '#3b82f62e',
        'editor.lineHighlightBackground': '#f6f7fb',
        'diffEditor.insertedTextBackground': '#10b98126',
        'diffEditor.insertedLineBackground': '#10b9811a',
        'diffEditor.removedTextBackground': '#ef44442b',
        'diffEditor.removedLineBackground': '#ef44441a',
        'editorGutter.background': '#ffffff'
      }
    });

    monaco.editor.defineTheme('gitx-dark', {
      base: 'vs-dark',
      inherit: true,
      rules: [],
      colors: {
        'editor.background': '#161b26',
        'editor.foreground': '#f3f4f6',
        'editorLineNumber.foreground': '#6b7280',
        'editorLineNumber.activeForeground': '#4a8ef7',
        'editor.selectionBackground': '#4a8ef73b',
        'editor.lineHighlightBackground': '#1c2230',
        'diffEditor.insertedTextBackground': '#10b98130',
        'diffEditor.insertedLineBackground': '#10b9811e',
        'diffEditor.removedTextBackground': '#ef444434',
        'diffEditor.removedLineBackground': '#ef44441e',
        'editorGutter.background': '#161b26'
      }
    });
  }

  function detectLanguage(filePath, explicitLanguage) {
    if (explicitLanguage && explicitLanguage !== 'auto') return explicitLanguage;
    if (!filePath) return 'plaintext';
    const normalized = filePath.replace(/\\/g, '/');
    const base = normalized.split('/').pop().toLowerCase();

    if (base === 'dockerfile' || base.startsWith('dockerfile.')) return 'dockerfile';
    if (base === 'makefile' || base === 'gnumakefile') return 'plaintext';
    if (base === '.gitignore' || base === '.gitattributes' || base === '.editorconfig' || base === '.env' || base.startsWith('.env.')) return 'ini';

    const dot = base.lastIndexOf('.');
    const ext = dot >= 0 ? base.slice(dot + 1) : '';
    const map = {
      cs: 'csharp', csx: 'csharp',
      swift: 'swift',
      ts: 'typescript', tsx: 'typescript', mts: 'typescript', cts: 'typescript',
      js: 'javascript', jsx: 'javascript', mjs: 'javascript', cjs: 'javascript',
      json: 'json', jsonc: 'json', csproj: 'xml', props: 'xml', targets: 'xml',
      xaml: 'xml', xml: 'xml', config: 'xml', plist: 'xml', svg: 'xml', slnx: 'xml',
      html: 'html', htm: 'html',
      css: 'css', scss: 'scss', less: 'less',
      md: 'markdown', markdown: 'markdown', mdx: 'markdown',
      yml: 'yaml', yaml: 'yaml',
      py: 'python', pyi: 'python',
      rs: 'rust',
      go: 'go',
      java: 'java', kt: 'kotlin', kts: 'kotlin',
      c: 'c', h: 'cpp', cpp: 'cpp', cc: 'cpp', cxx: 'cpp', hpp: 'cpp', mm: 'objective-c', m: 'objective-c',
      sh: 'shell', bash: 'shell', zsh: 'shell',
      ps1: 'powershell', psm1: 'powershell', psd1: 'powershell',
      bat: 'bat', cmd: 'bat',
      sql: 'sql',
      rb: 'ruby', php: 'php', lua: 'lua', r: 'r', dart: 'dart',
      ini: 'ini', toml: 'ini', iss: 'ini',
      graphql: 'graphql', gql: 'graphql',
      proto: 'protobuf'
    };
    return map[ext] || 'plaintext';
  }

  function commonEditorOptions(readOnly) {
    return {
      readOnly: !!readOnly,
      fontFamily: 'Consolas, "Cascadia Code", "Courier New", monospace',
      fontSize: settings.fontSize,
      lineHeight: settings.lineHeight,
      wordWrap: settings.wordWrap ? 'on' : 'off',
      renderWhitespace: settings.renderWhitespace || 'none',
      minimap: { enabled: !!settings.minimap },
      automaticLayout: true,
      scrollBeyondLastLine: false,
      smoothScrolling: true,
      roundedSelection: true,
      cursorBlinking: 'smooth',
      tabSize: 4,
      insertSpaces: true,
      folding: true,
      glyphMargin: false,
      lineNumbersMinChars: 4,
      fixedOverflowWidgets: true,
      contextmenu: true
    };
  }

  function applyThemeAndLayout() {
    document.documentElement.setAttribute('data-theme', settings.theme === 'dark' ? 'dark' : 'light');
    if (!monacoReady) return;
    monaco.editor.setTheme(settings.theme === 'dark' ? 'gitx-dark' : 'gitx-light');

    const opts = {
      fontSize: settings.fontSize,
      lineHeight: settings.lineHeight,
      wordWrap: settings.wordWrap ? 'on' : 'off',
      renderWhitespace: settings.renderWhitespace || 'none',
      minimap: { enabled: !!settings.minimap }
    };

    if (codeEditor) codeEditor.updateOptions(opts);
    if (diffEditor) {
      diffEditor.updateOptions({
        ...opts,
        ignoreTrimWhitespace: !!settings.ignoreTrimWhitespace,
        hideUnchangedRegions: { enabled: !!settings.hideUnchangedRegions }
      });
    }
    if (currentPreviewMode === 'split' || currentPreviewMode === 'preview') {
      renderRichPreviewNow();
    }
  }

  function disposeEditors() {
    if (codeEditor) {
      const m = codeEditor.getModel();
      codeEditor.dispose();
      codeEditor = null;
      if (m) m.dispose();
    }
    if (diffEditor) {
      const m = diffEditor.getModel();
      diffEditor.dispose();
      diffEditor = null;
      if (m) {
        if (m.original) m.original.dispose();
        if (m.modified) m.modified.dispose();
      }
    }
    gutterDecorationIds = [];
    conflictDecorationIds = [];
  }

  function getActiveEditableEditor() {
    if (activeKind === 'code') return codeEditor;
    if (activeKind === 'diff' && diffEditor) return diffEditor.getModifiedEditor();
    return null;
  }

  function getCurrentText() {
    const ed = getActiveEditableEditor();
    return ed && ed.getModel() ? ed.getModel().getValue() : '';
  }

  function emitCursorState(editor) {
    if (!editor) return;
    const pos = editor.getPosition();
    const model = editor.getModel();
    const sel = editor.getSelection();
    const selLen = sel && model ? model.getValueInRange(sel).length : 0;
    post('cursorChanged', {
      line: pos ? pos.lineNumber : 1,
      column: pos ? pos.column : 1,
      selectionLength: selLen,
      lineCount: model ? model.getLineCount() : 0
    });
  }

  function emitDirtyState(model, force) {
    if (!model) return;
    const dirty = !currentReadOnly && model.getAlternativeVersionId() !== savedVersionId;
    if (force || dirty !== lastReportedDirty) {
      lastReportedDirty = dirty;
      post('dirtyChanged', { dirty, versionId: model.getAlternativeVersionId() });
    }
  }

  // Lightweight LCS line diff for Git gutter indicators in Code editing mode
  function computeGutterMarkers(originalText, currentText) {
    if (originalText === null || originalText === undefined) return [];
    const oldLines = originalText.split(/\r?\n/);
    const newLines = currentText.split(/\r?\n/);
    if (oldLines.length + newLines.length > 6000) return [];

    // Trim shared prefix and suffix to keep DP fast even on mid-size files
    let start = 0;
    while (start < oldLines.length && start < newLines.length && oldLines[start] === newLines[start]) start++;
    let oldEnd = oldLines.length - 1;
    let newEnd = newLines.length - 1;
    while (oldEnd >= start && newEnd >= start && oldLines[oldEnd] === newLines[newEnd]) {
      oldEnd--;
      newEnd--;
    }

    const oldSlice = oldLines.slice(start, oldEnd + 1);
    const newSlice = newLines.slice(start, newEnd + 1);
    if (oldSlice.length === 0 && newSlice.length === 0) return [];

    // Guard against huge worst-case matrix; fall back to marking whole changed window
    if (oldSlice.length * newSlice.length > 1200000) {
      const decs = [];
      for (let ln = start + 1; ln <= newEnd + 1; ln++) {
        decs.push({ line: ln, kind: 'mod' });
      }
      if (decs.length === 0 && oldSlice.length > 0) {
        decs.push({ line: Math.min(start + 1, newLines.length), kind: 'del' });
      }
      return decs;
    }

    const m = oldSlice.length;
    const n = newSlice.length;
    const dp = Array.from({ length: m + 1 }, () => new Int32Array(n + 1));
    for (let i = m - 1; i >= 0; i--) {
      for (let j = n - 1; j >= 0; j--) {
        dp[i][j] = oldSlice[i] === newSlice[j]
          ? dp[i + 1][j + 1] + 1
          : Math.max(dp[i + 1][j], dp[i][j + 1]);
      }
    }

    const markers = [];
    let i = 0;
    let j = 0;
    while (i < m || j < n) {
      if (i < m && j < n && oldSlice[i] === newSlice[j]) {
        i++; j++;
      } else {
        const delStart = i;
        const addStart = j;
        while ((i < m || j < n) && !(i < m && j < n && oldSlice[i] === newSlice[j])) {
          if (i < m && (j === n || dp[i + 1][j] >= dp[i][j + 1])) i++;
          else j++;
        }
        const delCount = i - delStart;
        const addCount = j - addStart;
        if (addCount === 0 && delCount > 0) {
          markers.push({ line: Math.max(1, Math.min(start + addStart + 1, newLines.length)), kind: 'del' });
        } else {
          const kind = delCount > 0 ? 'mod' : 'add';
          for (let k = 0; k < addCount; k++) {
            markers.push({ line: start + addStart + k + 1, kind });
          }
        }
      }
    }
    return markers;
  }

  function refreshGutterDecorations() {
    if (!codeEditor || !codeEditor.getModel()) return;
    const model = codeEditor.getModel();
    const markers = computeGutterMarkers(currentOriginalBaseline, model.getValue());
    const newDecorations = markers.map((m) => ({
      range: new monaco.Range(m.line, 1, m.line, 1),
      options: {
        isWholeLine: true,
        linesDecorationsClassName:
          m.kind === 'add' ? 'gitx-gutter-add'
            : m.kind === 'del' ? 'gitx-gutter-del'
              : 'gitx-gutter-mod'
      }
    }));
    gutterDecorationIds = codeEditor.deltaDecorations(gutterDecorationIds, newDecorations);

    // Highlight any conflict markers when editing conflicted files
    const conflictDecs = [];
    const total = model.getLineCount();
    for (let ln = 1; ln <= total; ln++) {
      const txt = model.getLineContent(ln);
      if (txt.startsWith('<<<<<<<') || txt.startsWith('=======') || txt.startsWith('>>>>>>>') || txt.startsWith('|||||||')) {
        conflictDecs.push({
          range: new monaco.Range(ln, 1, ln, 1),
          options: { isWholeLine: true, className: 'gitx-conflict-marker-line' }
        });
      }
    }
    conflictDecorationIds = codeEditor.deltaDecorations(conflictDecorationIds, conflictDecs);
  }

  function updateValidationDiagnostics() {
    if (activeKind !== 'code' || !codeEditor || !codeEditor.getModel()) return;
    const model = codeEditor.getModel();
    if (currentPreviewKind !== 'yaml') {
      monaco.editor.setModelMarkers(model, 'gitx-yaml', []);
      return;
    }
    const res = window.GitXPreview.parseStructured('yaml', model.getValue());
    if (res.ok) {
      monaco.editor.setModelMarkers(model, 'gitx-yaml', []);
    } else {
      const mark = res.error && res.error.mark ? res.error.mark : { line: 0, column: 0 };
      const line = Math.max(1, (mark.line || 0) + 1);
      const col = Math.max(1, (mark.column || 0) + 1);
      monaco.editor.setModelMarkers(model, 'gitx-yaml', [{
        severity: monaco.MarkerSeverity.Error,
        message: String(res.error && res.error.reason ? res.error.reason : (res.error || 'Invalid YAML')),
        startLineNumber: line,
        startColumn: col,
        endLineNumber: line,
        endColumn: col + 1
      }]);
    }
  }

  function renderRichPreviewNow() {
    if (!currentPreviewKind || !window.GitXPreview) return;
    const text = getCurrentText();
    window.GitXPreview.render({
      container: previewContent,
      toolbar: previewToolbar,
      kind: currentPreviewKind,
      text,
      repoFileDir: currentRepoFileDir,
      isZh: settings.isZh,
      onOpenLink: (href) => post('openLink', { href }),
      onFormat: () => performFormatDocument(),
      onMinify: () => performMinifyJson()
    });
  }

  function schedulePreviewUpdate() {
    if (currentPreviewMode !== 'split' && currentPreviewMode !== 'preview') return;
    clearTimeout(previewDebounce);
    previewDebounce = setTimeout(renderRichPreviewNow, 180);
  }

  function applyLayoutMode(mode) {
    workspaceEl.classList.remove('mode-empty', 'mode-code', 'mode-diff', 'mode-split', 'mode-preview');
    if (activeKind === 'empty') {
      workspaceEl.classList.add('mode-empty');
      return;
    }
    if (activeKind === 'diff') {
      workspaceEl.classList.add('mode-diff');
      if (diffEditor) diffEditor.layout();
      return;
    }
    const effective = (mode === 'split' || mode === 'preview') && currentPreviewKind ? mode : 'code';
    currentPreviewMode = effective;
    workspaceEl.classList.add(`mode-${effective}`);
    if (effective === 'split') {
      editorPane.style.flex = `0 0 ${Math.round(splitRatio * 100)}%`;
      previewPane.style.flex = `1 1 ${Math.round((1 - splitRatio) * 100)}%`;
    } else {
      editorPane.style.flex = '';
      previewPane.style.flex = '';
    }
    if (effective === 'split' || effective === 'preview') {
      renderRichPreviewNow();
    }
    if (codeEditor) setTimeout(() => codeEditor && codeEditor.layout(), 0);
  }

  function wireEditorShortcuts(editor) {
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
      if (currentReadOnly) return;
      post('saveRequested', { content: editor.getModel() ? editor.getModel().getValue() : '' });
    });
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyP, () => {
      post('shortcut', { action: 'quickOpen' });
    });
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyE, () => {
      post('shortcut', { action: 'toggleEdit' });
    });
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyW, () => {
      post('shortcut', { action: 'closeFileTab' });
    });
  }

  function loadCode(msg) {
    disposeEditors();
    activeKind = 'code';
    currentFilePath = msg.path || '';
    currentRepoFileDir = msg.repoFileDir || '';
    currentOriginalBaseline = msg.originalContent !== undefined ? msg.originalContent : null;
    currentReadOnly = !!msg.readOnly;
    currentPreviewKind = window.GitXPreview ? window.GitXPreview.detectPreviewKind(currentFilePath) : null;
    currentPreviewMode = msg.previewMode || 'code';

    const lang = detectLanguage(currentFilePath, msg.language);
    const model = monaco.editor.createModel(msg.content || '', lang);
    savedVersionId = model.getAlternativeVersionId();
    lastReportedDirty = false;

    codeEditor = monaco.editor.create(monacoRoot, {
      ...commonEditorOptions(currentReadOnly),
      model
    });

    wireEditorShortcuts(codeEditor);

    model.onDidChangeContent(() => {
      emitDirtyState(model, false);
      clearTimeout(gutterDebounce);
      gutterDebounce = setTimeout(() => {
        refreshGutterDecorations();
        updateValidationDiagnostics();
      }, 220);
      schedulePreviewUpdate();
    });

    codeEditor.onDidChangeCursorPosition(() => emitCursorState(codeEditor));
    codeEditor.onDidChangeCursorSelection(() => emitCursorState(codeEditor));

    // Sync scroll in split markdown preview
    codeEditor.onDidScrollChange(() => {
      if (currentPreviewMode !== 'split' || currentPreviewKind !== 'markdown') return;
      const maxScroll = Math.max(1, codeEditor.getScrollHeight() - codeEditor.getLayoutInfo().height);
      const ratio = codeEditor.getScrollTop() / maxScroll;
      const previewMax = Math.max(0, previewContent.scrollHeight - previewContent.clientHeight);
      previewContent.scrollTop = ratio * previewMax;
    });

    applyLayoutMode(currentPreviewMode);
    refreshGutterDecorations();
    updateValidationDiagnostics();

    if (msg.line && msg.line > 0) {
      codeEditor.revealLineInCenter(msg.line);
      codeEditor.setPosition({ lineNumber: msg.line, column: 1 });
    }
    emitCursorState(codeEditor);
    emitDirtyState(model, true);
  }

  function loadDiff(msg) {
    disposeEditors();
    activeKind = 'diff';
    currentFilePath = msg.path || '';
    currentRepoFileDir = msg.repoFileDir || '';
    currentOriginalBaseline = null;
    currentReadOnly = !msg.editable;
    currentPreviewKind = null;
    currentPreviewMode = 'code';

    const lang = detectLanguage(currentFilePath, msg.language);
    const origModel = monaco.editor.createModel(msg.originalContent || '', lang);
    const modModel = monaco.editor.createModel(msg.modifiedContent || '', lang);
    savedVersionId = modModel.getAlternativeVersionId();
    lastReportedDirty = false;

    diffEditor = monaco.editor.createDiffEditor(monacoRoot, {
      ...commonEditorOptions(currentReadOnly),
      originalEditable: false,
      readOnly: currentReadOnly,
      renderSideBySide: msg.sideBySide !== false,
      ignoreTrimWhitespace: msg.ignoreTrimWhitespace !== undefined ? !!msg.ignoreTrimWhitespace : !!settings.ignoreTrimWhitespace,
      hideUnchangedRegions: { enabled: msg.hideUnchangedRegions !== undefined ? !!msg.hideUnchangedRegions : !!settings.hideUnchangedRegions },
      enableSplitViewResizing: true,
      renderIndicators: true,
      diffWordWrap: settings.wordWrap ? 'on' : 'off'
    });
    diffEditor.setModel({ original: origModel, modified: modModel });

    const modEd = diffEditor.getModifiedEditor();
    wireEditorShortcuts(modEd);
    wireEditorShortcuts(diffEditor.getOriginalEditor());

    modModel.onDidChangeContent(() => emitDirtyState(modModel, false));
    modEd.onDidChangeCursorPosition(() => emitCursorState(modEd));
    modEd.onDidChangeCursorSelection(() => emitCursorState(modEd));

    diffEditor.onDidUpdateDiff(() => {
      const changes = diffEditor.getLineChanges() || [];
      post('changeStats', { totalChanges: changes.length });
    });

    applyLayoutMode('code');
    if (msg.line && msg.line > 0) {
      modEd.revealLineInCenter(msg.line);
      modEd.setPosition({ lineNumber: msg.line, column: 1 });
    }
    emitCursorState(modEd);
    emitDirtyState(modModel, true);
  }

  function navigateChange(direction) {
    if (activeKind === 'diff' && diffEditor) {
      const changes = diffEditor.getLineChanges() || [];
      if (changes.length === 0) return;
      const modEd = diffEditor.getModifiedEditor();
      const curLine = modEd.getPosition() ? modEd.getPosition().lineNumber : 1;
      let target = null;
      if (direction > 0) {
        target = changes.find((c) => c.modifiedStartLineNumber > curLine) || changes[0];
      } else {
        for (let i = changes.length - 1; i >= 0; i--) {
          if (changes[i].modifiedStartLineNumber < curLine) { target = changes[i]; break; }
        }
        target = target || changes[changes.length - 1];
      }
      if (target) {
        const line = Math.max(1, target.modifiedStartLineNumber);
        modEd.revealLineInCenter(line);
        modEd.setPosition({ lineNumber: line, column: 1 });
      }
      return;
    }

    if (activeKind === 'code' && codeEditor && currentOriginalBaseline !== null) {
      const model = codeEditor.getModel();
      if (!model) return;
      const markers = computeGutterMarkers(currentOriginalBaseline, model.getValue());
      if (markers.length === 0) return;
      // Group contiguous lines into change blocks
      const starts = [];
      for (let i = 0; i < markers.length; i++) {
        if (i === 0 || markers[i].line > markers[i - 1].line + 1) starts.push(markers[i].line);
      }
      const curLine = codeEditor.getPosition() ? codeEditor.getPosition().lineNumber : 1;
      let target = null;
      if (direction > 0) target = starts.find((ln) => ln > curLine) || starts[0];
      else {
        for (let i = starts.length - 1; i >= 0; i--) {
          if (starts[i] < curLine) { target = starts[i]; break; }
        }
        target = target || starts[starts.length - 1];
      }
      if (target) {
        codeEditor.revealLineInCenter(target);
        codeEditor.setPosition({ lineNumber: target, column: 1 });
      }
    }
  }

  function performFormatDocument() {
    const ed = getActiveEditableEditor();
    if (!ed || !ed.getModel() || currentReadOnly) return;
    const model = ed.getModel();
    if (currentPreviewKind === 'json' || currentPreviewKind === 'yaml') {
      try {
        const formatted = window.GitXPreview.formatStructuredText(currentPreviewKind, model.getValue());
        const fullRange = model.getFullModelRange();
        ed.executeEdits('gitx-format', [{ range: fullRange, text: formatted, forceMoveMarkers: true }]);
        renderRichPreviewNow();
      } catch (err) {
        post('toast', { message: String(err.message || err), isError: true });
      }
      return;
    }
    ed.getAction('editor.action.formatDocument')?.run();
  }

  function performMinifyJson() {
    const ed = getActiveEditableEditor();
    if (!ed || !ed.getModel() || currentReadOnly || currentPreviewKind !== 'json') return;
    const model = ed.getModel();
    try {
      const minified = window.GitXPreview.minifyJsonText(model.getValue());
      const fullRange = model.getFullModelRange();
      ed.executeEdits('gitx-minify', [{ range: fullRange, text: minified, forceMoveMarkers: true }]);
      renderRichPreviewNow();
    } catch (err) {
      post('toast', { message: String(err.message || err), isError: true });
    }
  }

  function handleMessage(msg) {
    if (!msg || !msg.type) return;
    if (!monacoReady) {
      pendingMessages.push(msg);
      return;
    }

    switch (msg.type) {
      case 'configure':
        if (msg.theme) settings.theme = msg.theme;
        if (typeof msg.isZh === 'boolean') settings.isZh = msg.isZh;
        if (typeof msg.fontSize === 'number') settings.fontSize = msg.fontSize;
        if (typeof msg.lineHeight === 'number') settings.lineHeight = msg.lineHeight;
        if (typeof msg.wordWrap === 'boolean') settings.wordWrap = msg.wordWrap;
        if (typeof msg.renderWhitespace === 'string') settings.renderWhitespace = msg.renderWhitespace;
        if (typeof msg.minimap === 'boolean') settings.minimap = msg.minimap;
        if (typeof msg.ignoreTrimWhitespace === 'boolean') settings.ignoreTrimWhitespace = msg.ignoreTrimWhitespace;
        if (typeof msg.hideUnchangedRegions === 'boolean') settings.hideUnchangedRegions = msg.hideUnchangedRegions;
        applyThemeAndLayout();
        break;

      case 'loadCode':
        loadCode(msg);
        break;

      case 'loadDiff':
        loadDiff(msg);
        break;

      case 'setReadOnly': {
        currentReadOnly = !!msg.readOnly;
        const ed = getActiveEditableEditor();
        if (activeKind === 'diff' && diffEditor) {
          diffEditor.updateOptions({ readOnly: currentReadOnly });
        } else if (ed) {
          ed.updateOptions({ readOnly: currentReadOnly });
        }
        if (ed && ed.getModel()) emitDirtyState(ed.getModel(), true);
        break;
      }

      case 'setDiffSideBySide':
        if (activeKind === 'diff' && diffEditor) {
          diffEditor.updateOptions({ renderSideBySide: !!msg.sideBySide });
        }
        break;

      case 'setPreviewMode':
        if (activeKind === 'code') {
          applyLayoutMode(msg.previewMode || 'code');
        }
        break;

      case 'updateOriginal':
        if (activeKind === 'code') {
          currentOriginalBaseline = msg.originalContent !== undefined ? msg.originalContent : null;
          refreshGutterDecorations();
        } else if (activeKind === 'diff' && diffEditor && diffEditor.getOriginalEditor().getModel()) {
          diffEditor.getOriginalEditor().getModel().setValue(msg.originalContent || '');
        }
        break;

      case 'markSaved': {
        const ed = getActiveEditableEditor();
        if (ed && ed.getModel()) {
          savedVersionId = ed.getModel().getAlternativeVersionId();
          emitDirtyState(ed.getModel(), true);
        }
        break;
      }

      case 'reloadContent': {
        const ed = getActiveEditableEditor();
        if (ed && ed.getModel()) {
          const model = ed.getModel();
          const pos = ed.getPosition();
          model.setValue(msg.content || '');
          if (msg.markClean !== false) {
            savedVersionId = model.getAlternativeVersionId();
            emitDirtyState(model, true);
          }
          if (pos) ed.setPosition(pos);
          if (activeKind === 'code') {
            refreshGutterDecorations();
            updateValidationDiagnostics();
            schedulePreviewUpdate();
          }
        }
        break;
      }

      case 'requestContent':
        post('contentSnapshot', {
          requestId: msg.requestId || '',
          content: getCurrentText(),
          dirty: lastReportedDirty
        });
        break;

      case 'action': {
        const ed = getActiveEditableEditor();
        switch (msg.name) {
          case 'find':
            ed?.getAction('actions.find')?.run();
            break;
          case 'replace':
            ed?.getAction('editor.action.startFindReplaceAction')?.run();
            break;
          case 'gotoLine':
            ed?.getAction('editor.action.gotoLine')?.run();
            break;
          case 'nextChange':
            navigateChange(1);
            break;
          case 'prevChange':
            navigateChange(-1);
            break;
          case 'formatDoc':
            performFormatDocument();
            break;
          case 'minifyJson':
            performMinifyJson();
            break;
          case 'foldAll':
            ed?.getAction('editor.foldAll')?.run();
            break;
          case 'unfoldAll':
            ed?.getAction('editor.unfoldAll')?.run();
            break;
          case 'focus':
            ed?.focus();
            break;
        }
        break;
      }

      case 'clear':
        disposeEditors();
        activeKind = 'empty';
        currentPreviewKind = null;
        currentFilePath = '';
        emptyStateEl.textContent = msg.hint || '';
        applyLayoutMode('code');
        break;
    }
  }

  // Draggable splitter for split Markdown / SVG / JSON preview
  (function initSplitResizer() {
    let dragging = false;
    splitResizer.addEventListener('mousedown', (ev) => {
      ev.preventDefault();
      dragging = true;
      splitResizer.classList.add('dragging');
    });
    window.addEventListener('mousemove', (ev) => {
      if (!dragging) return;
      const rect = workspaceEl.getBoundingClientRect();
      if (rect.width <= 0) return;
      splitRatio = Math.max(0.22, Math.min(0.78, (ev.clientX - rect.left) / rect.width));
      editorPane.style.flex = `0 0 ${Math.round(splitRatio * 100)}%`;
      previewPane.style.flex = `1 1 ${Math.round((1 - splitRatio) * 100)}%`;
      if (codeEditor) codeEditor.layout();
    });
    window.addEventListener('mouseup', () => {
      if (!dragging) return;
      dragging = false;
      splitResizer.classList.remove('dragging');
    });
  })();

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
      try {
        const msg = typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
        handleMessage(msg);
      } catch (err) {
        post('error', { message: String(err) });
      }
    });
  }

  // Bootstrap offline Monaco from https://gitx.editor.local/vs
  window.MonacoEnvironment = {
    baseUrl: HOST_ORIGIN,
    getWorkerUrl: function () {
      return `${HOST_ORIGIN}vs/base/worker/workerMain.js`;
    }
  };

  require.config({
    paths: { vs: `${HOST_ORIGIN}vs` }
  });

  require(['vs/editor/editor.main'], function () {
    defineGitXThemes();
    monacoReady = true;
    applyThemeAndLayout();
    const queued = pendingMessages.splice(0, pendingMessages.length);
    for (const msg of queued) handleMessage(msg);
    post('ready', { version: '1.0' });
  });
})();
