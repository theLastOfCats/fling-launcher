import catalogs from "virtual:fling-locales";

const fallback = catalogs.en ?? {};

function detectLanguage(): string {
  const candidates: string[] = [];
  const win = window as unknown as {
    LocalizationManager?: { m_rgLocalesToUse?: string[] };
  };
  if (Array.isArray(win.LocalizationManager?.m_rgLocalesToUse)) {
    candidates.push(...win.LocalizationManager.m_rgLocalesToUse);
  }
  if (typeof navigator !== "undefined") {
    if (Array.isArray(navigator.languages)) candidates.push(...navigator.languages);
    if (navigator.language) candidates.push(navigator.language);
  }

  for (const raw of candidates) {
    const normalized = String(raw).trim().replace("_", "-").toLowerCase();
    if (catalogs[normalized]) return normalized;
    const shortCode = normalized.split("-")[0];
    if (catalogs[shortCode]) return shortCode;
  }
  return "en";
}

export function t(key: string): string {
  const lang = detectLanguage();
  return catalogs[lang]?.[key] ?? fallback[key] ?? key;
}

export function tf(key: string, params: Record<string, string | number>): string {
  let text = t(key);
  for (const [name, value] of Object.entries(params)) {
    text = text.split(`{${name}}`).join(String(value));
  }
  return text;
}
