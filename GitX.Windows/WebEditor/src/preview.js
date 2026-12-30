(function () {
  'use strict';

  const REPO_ORIGIN = 'https://gitx.repo.local/';
  let svgZoom = 1;

  function detectPreviewKind(filePath) {
    if (!filePath) return null;
    const lower = filePath.replace(/\\/g, '/').toLowerCase();
    if (lower.endsWith('.md') || lower.endsWith('.markdown') || lower.endsWith('.mdx')) return 'markdown';
    if (lower.endsWith('.svg')) return 'svg';
    if (lower.endsWith('.json') || lower.endsWith('.jsonc')) return 'json';
    if (lower.endsWith('.yml') || lower.endsWith('.yaml')) return 'yaml';
    return null;
  }

  function resolveRepoAssetUrl(rawHref, repoFileDir) {
    if (!rawHref) return '';
    const trimmed = rawHref.trim();
    if (/^(https?:|mailto:|tel:|#|data:image\/)/i.test(trimmed)) return trimmed;
    if (/^[a-z][a-z0-9+.-]*:/i.test(trimmed)) return '';

    const normalizedDir = (repoFileDir || '').replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
    const baseUrl = normalizedDir ? `${REPO_ORIGIN}${normalizedDir}/` : REPO_ORIGIN;
    try {
      const resolved = new URL(trimmed.replace(/\\/g, '/'), baseUrl);
      if (resolved.origin !== 'https://gitx.repo.local') return '';
      return resolved.href;
    } catch {
      return '';
    }
  }

  function escapeHtml(value) {
    return String(value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function renderMarkdown(container, toolbar, text, repoFileDir, onOpenLink) {
    toolbar.classList.add('hidden');
    toolbar.innerHTML = '';

    const markedApi = window.marked;
    const purify = window.DOMPurify;
    let rawHtml = '';
    if (markedApi && typeof markedApi.parse === 'function') {
      rawHtml = markedApi.parse(text || '', { gfm: true, breaks: false });
    } else {
      rawHtml = `<pre>${escapeHtml(text || '')}</pre>`;
    }

    const cleanHtml = purify
      ? purify.sanitize(rawHtml, {
          FORBID_TAGS: ['script', 'iframe', 'object', 'embed', 'form', 'style'],
          FORBID_ATTR: ['onerror', 'onload', 'onclick']
        })
      : rawHtml;

    const wrapper = document.createElement('div');
    wrapper.className = 'md-body';
    wrapper.innerHTML = cleanHtml;

    // Rewrite relative images to https://gitx.repo.local/ and block remote tracking images
    wrapper.querySelectorAll('img').forEach((img) => {
      const src = img.getAttribute('src') || '';
      if (/^https?:/i.test(src) && !src.startsWith(REPO_ORIGIN)) {
        img.removeAttribute('src');
        img.alt = (img.alt ? `${img.alt} ` : '') + '[offline blocked external image]';
        return;
      }
      const resolved = resolveRepoAssetUrl(src, repoFileDir);
      if (resolved) img.setAttribute('src', resolved);
      else img.removeAttribute('src');
    });

    wrapper.querySelectorAll('a').forEach((a) => {
      const href = a.getAttribute('href') || '';
      a.addEventListener('click', (ev) => {
        ev.preventDefault();
        if (href.startsWith('#')) {
          const target = wrapper.querySelector(CSS.escape ? `#${CSS.escape(href.slice(1))}` : `[id="${href.slice(1)}"]`);
          if (target) target.scrollIntoView({ behavior: 'smooth' });
          return;
        }
        if (typeof onOpenLink === 'function') onOpenLink(href);
      });
    });

    // Optional Monaco syntax colorization for fenced code blocks
    if (window.monaco && window.monaco.editor && typeof window.monaco.editor.colorize === 'function') {
      wrapper.querySelectorAll('pre > code').forEach((codeEl) => {
        const cls = Array.from(codeEl.classList).find((c) => c.startsWith('language-'));
        if (!cls) return;
        const lang = cls.replace('language-', '');
        const rawCode = codeEl.textContent || '';
        window.monaco.editor.colorize(rawCode, lang, {}).then((colored) => {
          if (colored) codeEl.innerHTML = colored;
        }).catch(() => {});
      });
    }

    container.innerHTML = '';
    container.appendChild(wrapper);
  }

  function renderSvg(container, toolbar, text, isZh) {
    const purify = window.DOMPurify;
    const cleanSvg = purify
      ? purify.sanitize(text || '', { USE_PROFILES: { svg: true, svgFilters: true } })
      : '';

    toolbar.classList.remove('hidden');
    toolbar.innerHTML = '';

    const zoomOut = document.createElement('button');
    zoomOut.textContent = '−';
    const zoomReset = document.createElement('button');
    zoomReset.textContent = `${Math.round(svgZoom * 100)}%`;
    const zoomIn = document.createElement('button');
    zoomIn.textContent = '+';
    const status = document.createElement('span');
    status.className = 'status-pill';
    status.textContent = isZh ? 'SVG 离线预览' : 'Offline SVG Preview';

    const stage = document.createElement('div');
    stage.className = 'svg-stage';
    const canvas = document.createElement('div');
    canvas.className = 'svg-canvas';
    canvas.innerHTML = cleanSvg || `<div class="data-error">${isZh ? '无效的 SVG 内容' : 'Invalid SVG content'}</div>`;
    canvas.style.transform = `scale(${svgZoom})`;
    stage.appendChild(canvas);

    function applyZoom(next) {
      svgZoom = Math.max(0.25, Math.min(4, Math.round(next * 100) / 100));
      canvas.style.transform = `scale(${svgZoom})`;
      zoomReset.textContent = `${Math.round(svgZoom * 100)}%`;
    }

    zoomOut.addEventListener('click', () => applyZoom(svgZoom - 0.25));
    zoomIn.addEventListener('click', () => applyZoom(svgZoom + 0.25));
    zoomReset.addEventListener('click', () => applyZoom(1));

    toolbar.append(zoomOut, zoomReset, zoomIn, status);
    container.innerHTML = '';
    container.appendChild(stage);
  }

  function buildDataTreeNode(key, value, depth) {
    const isArray = Array.isArray(value);
    const isObject = value !== null && typeof value === 'object';

    if (!isObject) {
      const leaf = document.createElement('div');
      leaf.className = 'tree-leaf';
      const keySpan = key !== null ? `<span class="t-key">${escapeHtml(key)}</span>: ` : '';
      let valHtml;
      if (value === null || value === undefined) valHtml = `<span class="t-null">null</span>`;
      else if (typeof value === 'string') valHtml = `<span class="t-str">"${escapeHtml(value)}"</span>`;
      else if (typeof value === 'number') valHtml = `<span class="t-num">${value}</span>`;
      else if (typeof value === 'boolean') valHtml = `<span class="t-bool">${value}</span>`;
      else valHtml = escapeHtml(String(value));
      leaf.innerHTML = keySpan + valHtml;
      return leaf;
    }

    const entries = isArray ? value.map((v, i) => [String(i), v]) : Object.entries(value);
    const details = document.createElement('details');
    details.className = 'tree-node';
    if (depth < 2) details.open = true;

    const summary = document.createElement('summary');
    const keyPart = key !== null ? `<span class="t-key">${escapeHtml(key)}</span>` : `<span class="t-key">${isArray ? 'root[]' : 'root{}'}</span>`;
    const meta = isArray ? `[${entries.length}]` : `{${entries.length}}`;
    summary.innerHTML = `${keyPart}<span class="t-meta">${meta}</span>`;
    details.appendChild(summary);

    const limit = 400;
    const slice = entries.slice(0, limit);
    for (const [childKey, childVal] of slice) {
      details.appendChild(buildDataTreeNode(childKey, childVal, depth + 1));
    }
    if (entries.length > limit) {
      const more = document.createElement('div');
      more.className = 'tree-leaf t-meta';
      more.textContent = `… (${entries.length - limit} more entries)`;
      details.appendChild(more);
    }
    return details;
  }

  function parseStructured(kind, text) {
    if (kind === 'json') {
      try {
        const parsed = JSON.parse(text);
        return { ok: true, value: parsed, error: null };
      } catch (err) {
        return { ok: false, value: null, error: err };
      }
    }
    if (kind === 'yaml') {
      if (!window.jsyaml || typeof window.jsyaml.load !== 'function') {
        return { ok: false, value: null, error: new Error('js-yaml library not loaded') };
      }
      try {
        const parsed = window.jsyaml.load(text);
        return { ok: true, value: parsed, error: null };
      } catch (err) {
        return { ok: false, value: null, error: err };
      }
    }
    return { ok: false, value: null, error: new Error('Unsupported format') };
  }

  function renderStructuredData(container, toolbar, kind, text, isZh, callbacks) {
    const parsed = parseStructured(kind, text || '');
    toolbar.classList.remove('hidden');
    toolbar.innerHTML = '';

    if (callbacks && typeof callbacks.onFormat === 'function') {
      const fmtBtn = document.createElement('button');
      fmtBtn.textContent = isZh ? '格式化' : 'Format';
      fmtBtn.addEventListener('click', () => callbacks.onFormat());
      toolbar.appendChild(fmtBtn);
    }
    if (kind === 'json' && callbacks && typeof callbacks.onMinify === 'function') {
      const minBtn = document.createElement('button');
      minBtn.textContent = isZh ? '压缩' : 'Minify';
      minBtn.addEventListener('click', () => callbacks.onMinify());
      toolbar.appendChild(minBtn);
    }

    const expandBtn = document.createElement('button');
    expandBtn.textContent = isZh ? '全部展开' : 'Expand All';
    const collapseBtn = document.createElement('button');
    collapseBtn.textContent = isZh ? '全部折叠' : 'Collapse All';
    toolbar.append(expandBtn, collapseBtn);

    const status = document.createElement('span');
    status.className = `status-pill ${parsed.ok ? 'ok' : 'err'}`;
    status.textContent = parsed.ok
      ? (isZh ? `✓ ${kind.toUpperCase()} 语法有效` : `✓ Valid ${kind.toUpperCase()}`)
      : (isZh ? `✕ ${kind.toUpperCase()} 语法错误` : `✕ Invalid ${kind.toUpperCase()}`);
    toolbar.appendChild(status);

    container.innerHTML = '';
    if (!parsed.ok) {
      const errBox = document.createElement('div');
      errBox.className = 'data-error';
      errBox.textContent = parsed.error ? String(parsed.error.message || parsed.error) : 'Parse error';
      container.appendChild(errBox);
      return parsed;
    }

    const root = document.createElement('div');
    root.className = 'data-tree tree-root';
    root.appendChild(buildDataTreeNode(null, parsed.value, 0));
    container.appendChild(root);

    expandBtn.addEventListener('click', () => root.querySelectorAll('details').forEach((d) => { d.open = true; }));
    collapseBtn.addEventListener('click', () => root.querySelectorAll('details').forEach((d, idx) => { d.open = idx === 0; }));
    return parsed;
  }

  function formatStructuredText(kind, text) {
    if (kind === 'json') {
      return JSON.stringify(JSON.parse(text), null, 2);
    }
    if (kind === 'yaml' && window.jsyaml) {
      const obj = window.jsyaml.load(text);
      return window.jsyaml.dump(obj, { indent: 2, lineWidth: 120, noRefs: true });
    }
    return text;
  }

  function minifyJsonText(text) {
    return JSON.stringify(JSON.parse(text));
  }

  window.GitXPreview = {
    detectPreviewKind,
    parseStructured,
    formatStructuredText,
    minifyJsonText,
    render: function (opts) {
      const { container, toolbar, kind, text, repoFileDir, isZh, onOpenLink, onFormat, onMinify } = opts;
      if (kind === 'markdown') {
        renderMarkdown(container, toolbar, text, repoFileDir, onOpenLink);
        return { ok: true };
      }
      if (kind === 'svg') {
        renderSvg(container, toolbar, text, isZh);
        return { ok: true };
      }
      if (kind === 'json' || kind === 'yaml') {
        return renderStructuredData(container, toolbar, kind, text, isZh, { onFormat, onMinify });
      }
      toolbar.classList.add('hidden');
      container.innerHTML = '';
      return { ok: true };
    }
  };
})();
