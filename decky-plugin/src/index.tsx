import { callable, definePlugin, toaster } from "@decky/api";
import {
  ButtonItem,
  ConfirmModal,
  DropdownItem,
  PanelSection,
  PanelSectionRow,
  Router,
  showModal,
  staticClasses,
} from "@decky/ui";
import { useCallback, useEffect, useState } from "react";
import { t, tf } from "./i18n";

interface PrefixInfo {
  path: string;
  proton_dir: string;
  ready: boolean;
  unknown: boolean;
  dotnet_ready: boolean;
  vc_ready: boolean;
  missing: string[];
  unknown_reason?: string | null;
}

interface DownloadedItem {
  dir: string;
  label: string;
  page_url: string;
  download_url: string;
  sha256: string;
}

interface StatusResponse {
  ok: boolean;
  error?: string;
  app_id?: number;
  name?: string;
  running?: boolean;
  prefix?: PrefixInfo;
  downloaded?: DownloadedItem[];
}

interface CatalogMatch {
  title: string;
  slug: string;
  page_url: string;
}

interface ReleaseItem {
  label: string;
  page_url: string;
  download_url: string;
}

interface CliResult {
  ok: boolean;
  error?: string;
  pid?: number;
  label?: string;
  matches?: CatalogMatch[];
  releases?: ReleaseItem[];
}

const getStatus = callable<[appid: number], StatusResponse>("get_status");
const searchFling = callable<[appid: number, query: string], CliResult>("search_fling");
const getReleases = callable<[slug: string], CliResult>("get_releases");
const downloadTrainer = callable<
  [appid: number, url: string, page: string, label: string],
  CliResult
>("download_trainer");
const runTrainer = callable<[appid: number, trainer_dir: string], CliResult>("run_trainer");
const deleteTrainer = callable<[appid: number, trainer_dir: string], CliResult>("delete_trainer");

function Content() {
  const runningApp = Router.MainRunningApp;
  const appId = runningApp ? Number(runningApp.appid) : 0;

  const [status, setStatus] = useState<StatusResponse | null>(null);
  const [matches, setMatches] = useState<CatalogMatch[]>([]);
  const [selectedSlug, setSelectedSlug] = useState<string>("");
  const [releases, setReleases] = useState<ReleaseItem[]>([]);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string>("");

  const refreshStatus = useCallback(async () => {
    if (!appId) {
      setStatus(null);
      return;
    }
    const res = await getStatus(appId);
    setStatus(res);
    if (!res.ok && res.error) setMessage(res.error);
  }, [appId]);

  useEffect(() => {
    setMatches([]);
    setSelectedSlug("");
    setReleases([]);
    setMessage("");
    void refreshStatus();
  }, [appId, refreshStatus]);

  const handleLoadReleases = async (slug: string) => {
    setSelectedSlug(slug);
    setBusy(true);
    setMessage(t("decky.msg.fetching_releases"));
    try {
      const res = await getReleases(slug);
      if (!res.ok) {
        setMessage(res.error ?? t("decky.msg.no_zip"));
        return;
      }
      const list = res.releases ?? [];
      setReleases(list);
      setMessage(
        list.length > 0
          ? tf("decky.msg.releases_found", { count: list.length })
          : t("decky.msg.no_zip")
      );
    } finally {
      setBusy(false);
    }
  };

  const handleSearch = async () => {
    if (!appId) return;
    setBusy(true);
    setMessage(t("decky.msg.searching"));
    try {
      const res = await searchFling(appId, "");
      if (!res.ok) {
        setMessage(res.error ?? t("decky.msg.no_match"));
        return;
      }
      const found = res.matches ?? [];
      setMatches(found);
      if (found.length === 0) {
        setReleases([]);
        setMessage(t("decky.msg.no_match"));
        return;
      }
      await handleLoadReleases(found[0].slug);
    } finally {
      setBusy(false);
    }
  };

  const handleDownload = async (release: ReleaseItem) => {
    if (!appId) return;
    setBusy(true);
    setMessage(tf("decky.msg.downloading", { label: release.label }));
    try {
      const res = await downloadTrainer(appId, release.download_url, release.page_url, release.label);
      if (!res.ok) {
        setMessage(res.error ?? "Download failed.");
        return;
      }
      const doneText = tf("decky.msg.downloaded", { label: release.label });
      toaster.toast({ title: t("app.name"), body: doneText });
      setMessage(doneText);
      await refreshStatus();
    } finally {
      setBusy(false);
    }
  };

  const handleRun = (item: DownloadedItem) => {
    if (!appId || !status?.prefix) return;
    showModal(
      <ConfirmModal
        strTitle={t("decky.modal.run_title")}
        strDescription={tf("decky.modal.run_body", {
          game: status.name ?? `App ${appId}`,
          label: item.label,
          source: item.download_url,
          prefix: status.prefix.path,
        })}
        strOKButtonText={t("decky.run")}
        onOK={async () => {
          setBusy(true);
          try {
            const res = await runTrainer(appId, item.dir);
            if (!res.ok) {
              setMessage(res.error ?? "Could not start trainer.");
              return;
            }
            const pid = res.pid ?? 0;
            toaster.toast({
              title: t("app.name"),
              body: tf("decky.msg.started_toast", { pid }),
            });
            setMessage(tf("decky.msg.started", { pid }));
          } finally {
            setBusy(false);
          }
        }}
      />
    );
  };

  const handleDelete = (item: DownloadedItem) => {
    if (!appId) return;
    showModal(
      <ConfirmModal
        strTitle={t("decky.modal.delete_title")}
        strDescription={tf("decky.modal.delete_body", { label: item.label })}
        strOKButtonText={t("decky.delete")}
        onOK={async () => {
          setBusy(true);
          try {
            const res = await deleteTrainer(appId, item.dir);
            if (!res.ok) {
              setMessage(res.error ?? "Delete failed.");
              return;
            }
            setMessage(tf("decky.msg.deleted", { label: item.label }));
            await refreshStatus();
          } finally {
            setBusy(false);
          }
        }}
      />
    );
  };

  if (!appId) {
    return (
      <PanelSection title={t("app.name")}>
        <PanelSectionRow>
          <div>{t("decky.empty")}</div>
        </PanelSectionRow>
      </PanelSection>
    );
  }

  const downloaded = status?.downloaded ?? [];
  const prefix = status?.prefix;

  return (
    <>
      <PanelSection title={status?.name ?? runningApp?.display_name ?? `App ${appId}`}>
        <PanelSectionRow>
          <div>
            <div>
              <strong>{t("decky.game_label")}</strong>{" "}
              {status?.running ? t("decky.game_running") : t("decky.game_not_detected")}
            </div>
            <div>
              <strong>{t("decky.prefix_label")}</strong>{" "}
              {prefix?.ready
                ? t("decky.prefix_ready")
                : prefix?.missing?.length
                ? tf("decky.prefix_missing", { items: prefix.missing.join(", ") })
                : prefix?.unknown_reason ?? t("decky.prefix_checking")}
            </div>
          </div>
        </PanelSectionRow>
        <PanelSectionRow>
          <ButtonItem layout="below" disabled={busy} onClick={() => void refreshStatus()}>
            {t("decky.refresh")}
          </ButtonItem>
        </PanelSectionRow>
        {message && (
          <PanelSectionRow>
            <div style={{ fontSize: "12px", opacity: 0.85 }}>{message}</div>
          </PanelSectionRow>
        )}
      </PanelSection>

      <PanelSection title={t("decky.downloaded.heading")}>
        {downloaded.length === 0 ? (
          <PanelSectionRow>
            <div style={{ fontSize: "12px", opacity: 0.8 }}>{t("decky.downloaded.empty")}</div>
          </PanelSectionRow>
        ) : (
          downloaded.map((item) => (
            <PanelSectionRow key={item.dir}>
              <ButtonItem
                layout="below"
                label={item.label}
                disabled={busy || !status?.running || !prefix?.ready}
                onClick={() => handleRun(item)}
              >
                {t("decky.run")}
              </ButtonItem>
              <ButtonItem layout="below" disabled={busy} onClick={() => handleDelete(item)}>
                {t("decky.delete")}
              </ButtonItem>
            </PanelSectionRow>
          ))
        )}
      </PanelSection>

      <PanelSection title={t("decky.find.heading")}>
        <PanelSectionRow>
          <ButtonItem layout="below" disabled={busy} onClick={() => void handleSearch()}>
            {t("decky.search")}
          </ButtonItem>
        </PanelSectionRow>
        {matches.length > 1 && (
          <PanelSectionRow>
            <DropdownItem
              label={t("decky.matched_page")}
              selectedOption={selectedSlug}
              rgOptions={matches.map((m) => ({ data: m.slug, label: m.title }))}
              onChange={(opt) => void handleLoadReleases(String(opt.data))}
            />
          </PanelSectionRow>
        )}
        {releases.map((rel) => (
          <PanelSectionRow key={rel.download_url}>
            <ButtonItem layout="below" label={rel.label} disabled={busy} onClick={() => void handleDownload(rel)}>
              {t("decky.download")}
            </ButtonItem>
          </PanelSectionRow>
        ))}
      </PanelSection>
    </>
  );
}

export default definePlugin(() => ({
  name: "FLiNG Launcher",
  titleView: <div className={staticClasses.Title}>FLiNG Launcher</div>,
  content: <Content />,
  icon: (
    <svg viewBox="0 0 160 124" width="20" height="16" fill="currentColor">
      <path d="M 0,0 L 88,0 L 76,24 L 26,24 L 26,52 L 70,52 L 60,76 L 26,76 L 26,124 L 0,124 Z" />
      <path d="M 82,30 L 108,30 L 108,100 L 158,100 L 144,124 L 82,124 Z M 118,0 L 160,0 L 160,42 L 145,42 L 145,25 L 126,44 L 116,34 L 135,15 L 118,15 Z" />
    </svg>
  ),
}));
