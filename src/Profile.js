(() => {
  if (location.origin !== 'https://aiapi.usst.edu.cn' || window !== window.top) return null;
  if (!/^\/profile\/?$/.test(location.pathname)) {
    // The portal may land on the dashboard with its sidebar collapsed.
    if (/^\/dashboard(?:\/|$)/.test(location.pathname)) return 'open-profile';
    const link = document.querySelector('a[href="/profile"]');
    return link && link.getClientRects().length ? 'open-profile' : null;
  }

  const main = document.querySelector('main, [role="main"]');
  if (!main || !main.getClientRects().length || main.querySelector('input[type="password"]')) return null;
  const visible = main.innerText.replace(/\s+/g, ' ');
  const ids = [...visible.matchAll(/(?:用户\s*ID|User\s+ID)\s*[:：#]?\s*([1-9]\d{0,18})\b/gi)];
  const balances = [...visible.matchAll(/(?:当前余额|Current balance)\s*[:：]?\s*([0-9][0-9,，]*(?:\.\d+)?\s*[kK万]?)\s*(?:剩余配额|剩余额度|Remaining quota)/gi)];
  if (ids.length !== 1 || balances.length !== 1) return null;
  // Use the visible current status only. Calendar entries and past check-ins do not count.
  const controls = 'button,[role="button"],[role="status"],[role="alert"]';
  const checkedIn = [...main.querySelectorAll(controls + ',span,p,div')].some(el => {
    if (!(el instanceof HTMLElement) || !/^(?:今日|今天)?已签到$/.test(el.textContent.trim())) return false;
    if (!el.getClientRects().length || getComputedStyle(el).visibility !== 'visible' ||
        el.closest('[hidden],[aria-hidden="true"],table,[role="grid"]')) return false;
    const label = el.innerText.trim();
    if (/^(今日|今天)已签到$/.test(label)) return true;
    if (label !== '已签到') return false;
    return el.matches(controls) || /(?:每日签到|今日签到|签到状态)\s*[:：]?\s*已签到/.test(el.parentElement.innerText);
  });
  return [ids[0][1], balances[0][1].trim(), checkedIn];
})()
