(() => {
  if (document.getElementById('agy-ai-fab')) return;

  const style = document.createElement('style');
  style.textContent = `
    #agy-ai-fab {
      position: fixed;
      right: 20px;
      bottom: 20px;
      z-index: 99998;
      display: inline-flex;
      align-items: center;
      gap: 7px;
      height: 36px;
      padding: 0 14px;
      border-radius: 999px;
      border: 1px solid rgba(255, 255, 255, 0.14);
      background: rgba(17, 17, 20, 0.94);
      backdrop-filter: blur(10px);
      color: #f4f4f5;
      font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", sans-serif;
      font-size: 12.5px;
      font-weight: 500;
      cursor: pointer;
      box-shadow: 0 8px 24px rgba(0, 0, 0, 0.5);
      transition: transform 0.15s ease, border-color 0.15s ease, background 0.15s ease;
    }
    #agy-ai-fab:hover {
      transform: translateY(-1px);
      border-color: rgba(99, 102, 241, 0.65);
      background: #18181c;
    }
    #agy-ai-fab.hidden {
      display: none;
    }
    #agy-ai-panel {
      position: fixed;
      top: 0;
      right: 0;
      bottom: 0;
      left: 280px;
      z-index: 99990;
      background: #09090b;
      border-left: 1px solid rgba(255, 255, 255, 0.08);
      display: none;
    }
    #agy-ai-panel.open {
      display: flex;
    }
    #agy-ai-frame {
      flex: 1;
      width: 100%;
      height: 100%;
      border: none;
      background: #09090b;
    }
  `;
  document.head.appendChild(style);

  const fab = document.createElement('button');
  fab.id = 'agy-ai-fab';
  fab.type = 'button';
  fab.innerHTML = `<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="#a5b4fc" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m12 3-1.9 5.8a2 2 0 0 1-1.3 1.3L3 12l5.8 1.9a2 2 0 0 1 1.3 1.3L12 21l1.9-5.8a2 2 0 0 1 1.3-1.3L21 12l-5.8-1.9a2 2 0 0 1-1.3-1.3Z"/></svg><span>Ask AI</span>`;

  const panel = document.createElement('div');
  panel.id = 'agy-ai-panel';
  panel.innerHTML = `<iframe id="agy-ai-frame" title="AntigravityGateway AI Assistant"></iframe>`;

  document.body.appendChild(fab);
  document.body.appendChild(panel);

  const frame = panel.querySelector('#agy-ai-frame');
  let loaded = false;

  function syncPanelBounds() {
    if (window.innerWidth < 900) {
      panel.style.left = '0px';
      return;
    }
    const candidates = document.querySelectorAll('aside, .t-doc__sidebar, [class*="sidebar"]');
    let maxRight = 0;
    for (const el of candidates) {
      const rect = el.getBoundingClientRect();
      if (rect.left <= 20 && rect.width >= 180 && rect.width <= 460 && rect.height > 200) {
        if (rect.right > maxRight) maxRight = rect.right;
      }
    }
    panel.style.left = `${Math.round(maxRight || 280)}px`;
  }

  function isIntroRoute() {
    const h = (window.location.hash || '').replace(/^#/, '').toLowerCase();
    return !h || h === '/' || h === 'ai-chat' || h === 'description/introduction' || h === 'introduction';
  }

  function renameIntroMenu() {
    const sidebar = document.querySelector('aside, .t-doc__sidebar, [class*="sidebar"]');
    if (!sidebar) return;
    const nodes = sidebar.querySelectorAll('a, button, span');
    for (const el of nodes) {
      if (el.children.length === 0 && /^introduction$/i.test((el.textContent || '').trim())) {
        el.textContent = '✨ AI Chat';
      }
    }
  }

  function toggle(open, syncHash = false) {
    const willOpen = typeof open === 'boolean' ? open : !panel.classList.contains('open');
    if (willOpen) {
      syncPanelBounds();
      if (!loaded) {
        frame.src = '/chat?embed=1';
        loaded = true;
      }
      if (syncHash && window.location.hash !== '#ai-chat') {
        history.replaceState(null, '', '#ai-chat');
      }
    }
    panel.classList.toggle('open', willOpen);
    fab.classList.toggle('hidden', willOpen);
  }

  // Replace Scalar's default Introduction view with our AI Chatbot on initial load
  function initLanding() {
    renameIntroMenu();
    if (isIntroRoute()) {
      toggle(true, true);
      // Re-sync once Scalar finishes mounting its sidebar
      setTimeout(() => { syncPanelBounds(); renameIntroMenu(); }, 250);
      setTimeout(() => { syncPanelBounds(); renameIntroMenu(); }, 800);
    } else {
      setTimeout(renameIntroMenu, 300);
      setTimeout(renameIntroMenu, 1000);
    }

    const observer = new MutationObserver(() => renameIntroMenu());
    observer.observe(document.body, { childList: true, subtree: true });
  }

  fab.addEventListener('click', () => toggle(true, true));
  window.addEventListener('resize', () => {
    if (panel.classList.contains('open')) syncPanelBounds();
  });

  window.addEventListener('hashchange', () => {
    toggle(isIntroRoute());
  });

  window.addEventListener('message', (e) => {
    if (e.data === 'agy-close-drawer') toggle(false);
  });

  document.addEventListener('click', (e) => {
    const target = e.target && e.target.closest ? e.target.closest('button, a') : null;
    if (!target || target.id === 'agy-ai-fab') return;

    const label = (target.innerText || target.getAttribute('aria-label') || '').trim();
    if (/^(ask\s*ai|introduction|✨\s*ai\s*chat|ai\s*chat)$/i.test(label)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      toggle(true, true);
      return;
    }

    if (panel.classList.contains('open') && target.closest('aside, .t-doc__sidebar, [class*="sidebar"]')) {
      toggle(false);
    }
  }, true);

  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && panel.classList.contains('open')) toggle(false);
  });

  if (document.readyState === 'complete') {
    initLanding();
  } else {
    window.addEventListener('load', initLanding, { once: true });
  }
})();
