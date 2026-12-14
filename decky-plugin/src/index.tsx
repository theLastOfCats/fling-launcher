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
    setMessage("Fetching releases…");
    try {
      const res = await getReleases(slug);
      if (!res.ok) {
        setMessage(res.error ?? "Could not load releases.");
        return;
      }
      const list = res.releases ?? [];
      setReleases(list);
      setMessage(list.length > 0 ? `${list.length} standalone ZIP release(s) found.` : "No standalone ZIP found.");
    } finally {
      setBusy(false);
    }
  };

  const handleSearch = async () => {
    if (!appId) return;
    setBusy(true);
    setMessage("Searching FLiNG catalogue…");
    try {
      const res = await searchFling(appId, "");
      if (!res.ok) {
        setMessage(res.error ?? "Search failed.");
        return;
      }
      const found = res.matches ?? [];
      setMatches(found);
      if (found.length === 0) {
        setReleases([]);
        setMessage("No FLiNG trainer matched this game.");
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
    setMessage(`Downloading ${release.label}…`);
    try {
      const res = await downloadTrainer(appId, release.download_url, release.page_url, release.label);
      if (!res.ok) {
        setMessage(res.error ?? "Download failed.");
        return;
      }
      toaster.toast({ title: "FLiNG Launcher", body: `Downloaded ${release.label}` });
      setMessage(`Downloaded ${release.label}.`);
      await refreshStatus();
    } finally {
      setBusy(false);
    }
  };

  const handleRun = (item: DownloadedItem) => {
    if (!appId || !status?.prefix) return;
    showModal(
      <ConfirmModal
        strTitle="Run FLiNG trainer"
        strDescription={
          `Game: ${status.name}\n` +
          `Trainer: ${item.label}\n` +
          `Source: ${item.download_url}\n` +
          `Prefix: ${status.prefix.path}\n\n` +
          "Proton is not a security sandbox. Run this trainer inside the live game session?"
        }
        strOKButtonText="Run trainer"
        onOK={async () => {
          setBusy(true);
          try {
            const res = await runTrainer(appId, item.dir);
            if (!res.ok) {
              setMessage(res.error ?? "Could not start trainer.");
              return;
            }
            toaster.toast({
              title: "FLiNG Launcher",
              body: `Trainer started (pid ${res.pid}). Switch window via Steam button.`,
            });
            setMessage(`Trainer started (pid ${res.pid}).`);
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
        strTitle="Delete cached trainer"
        strDescription={`Delete ${item.label} from disk?`}
        strOKButtonText="Delete"
        onOK={async () => {
          setBusy(true);
          try {
            const res = await deleteTrainer(appId, item.dir);
            if (!res.ok) {
              setMessage(res.error ?? "Delete failed.");
              return;
            }
            setMessage(`Deleted ${item.label}.`);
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
      <PanelSection title="FLiNG Launcher">
        <PanelSectionRow>
          <div>Start an offline single-player Steam game, then open this panel to attach a trainer.</div>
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
              <strong>Game:</strong> {status?.running ? "Running in prefix" : "Not detected yet"}
            </div>
            <div>
              <strong>Prefix:</strong>{" "}
              {prefix?.ready
                ? "Ready (.NET 4.8 & VC++ 2022)"
                : prefix?.missing?.length
                ? `Missing ${prefix.missing.join(", ")} — prepare in Desktop Mode`
                : prefix?.unknown_reason ?? "Checking…"}
            </div>
          </div>
        </PanelSectionRow>
        <PanelSectionRow>
          <ButtonItem layout="below" disabled={busy} onClick={() => void refreshStatus()}>
            Refresh status
          </ButtonItem>
        </PanelSectionRow>
        {message && (
          <PanelSectionRow>
            <div style={{ fontSize: "12px", opacity: 0.85 }}>{message}</div>
          </PanelSectionRow>
        )}
      </PanelSection>

      <PanelSection title="Downloaded trainers">
        {downloaded.length === 0 ? (
          <PanelSectionRow>
            <div style={{ fontSize: "12px", opacity: 0.8 }}>No downloaded trainer for this game yet.</div>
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
                Run trainer
              </ButtonItem>
              <ButtonItem layout="below" disabled={busy} onClick={() => handleDelete(item)}>
                Delete
              </ButtonItem>
            </PanelSectionRow>
          ))
        )}
      </PanelSection>

      <PanelSection title="Find on FLiNG">
        <PanelSectionRow>
          <ButtonItem layout="below" disabled={busy} onClick={() => void handleSearch()}>
            Search FLiNG
          </ButtonItem>
        </PanelSectionRow>
        {matches.length > 1 && (
          <PanelSectionRow>
            <DropdownItem
              label="Matched page"
              selectedOption={selectedSlug}
              rgOptions={matches.map((m) => ({ data: m.slug, label: m.title }))}
              onChange={(opt) => void handleLoadReleases(String(opt.data))}
            />
          </PanelSectionRow>
        )}
        {releases.map((rel) => (
          <PanelSectionRow key={rel.download_url}>
            <ButtonItem layout="below" label={rel.label} disabled={busy} onClick={() => void handleDownload(rel)}>
              Download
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
    <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2">
      <line x1="12" y1="3" x2="12" y2="21" />
      <line x1="3" y1="12" x2="21" y2="12" />
      <circle cx="12" cy="12" r="5" />
    </svg>
  ),
}));
