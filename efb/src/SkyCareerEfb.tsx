import { App, AppBootMode, AppSuspendMode, AppView, AppViewProps, Efb, RequiredProps, TVNode } from "@microsoft/msfs-efb-api";
import { FSComponent, VNode } from "@microsoft/msfs-sdk";

import "./SkyCareerEfb.css";

/** Defined in build.mjs: coui://html_ui/efb_ui/efb_apps/SkyCareerEfb */
declare const BASE_URL: string;

/**
 * The SkyCareer app serves the actual UI (efb/web in the repo) on a local port;
 * this package is only a shell that shows it in an iframe, so the UI updates with
 * the app. The installer replaces the placeholder below with the configured port (and reads it back from there).
 */
const PORT_TEXT = "SKYCAREER_PORT=%%SKYCAREER_PORT%%";
const DEFAULT_PORT = 47811;

function clientUrl(): string {
  const port = parseInt(PORT_TEXT.substring(PORT_TEXT.indexOf("=") + 1), 10);
  return "http://127.0.0.1:" + (port >= 1 && port <= 65535 ? port : DEFAULT_PORT) + "/efb/";
}

const RELOAD_MIN_MS = 4000;
const RELOAD_MAX_MS = 30000;
/** How long after an iframe load the page gets to confirm itself (load also fires for error documents). */
const CONFIRM_MS = 5000;

interface SubNumber {
  get(): number;
  sub(handler: () => void, initialNotify?: boolean): unknown;
}

interface PanelSizeGlobal {
  width: SubNumber;
  height: SubNumber;
}

class SkyCareerEfbView extends AppView<RequiredProps<AppViewProps, "bus">> {
  private readonly rootRef = FSComponent.createRef<HTMLDivElement>();
  private readonly waitRef = FSComponent.createRef<HTMLDivElement>();
  private readonly waitTextRef = FSComponent.createRef<HTMLDivElement>();
  private frame: HTMLIFrameElement | null = null;
  private ready = false;
  private confirmed = false;
  private reloadTimer: number | null = null;
  private confirmTimer: number | null = null;
  private reloadDelay = RELOAD_MIN_MS;
  private reloadCount = 0;
  private messagesBound = false;
  private panelBound = false;

  public render(): VNode {
    return (
      <div class="skycareer-efb" ref={this.rootRef}>
        <div class="skycareer-efb-waiting" ref={this.waitRef}>
          <div class="skycareer-efb-spinner" />
          <div class="skycareer-efb-title">SkyCareer</div>
          <div class="skycareer-efb-text" ref={this.waitTextRef}>Connecting to SkyCareer...</div>
        </div>
      </div>
    );
  }

  public onOpen(): void {
    this.bindMessages();
    this.ensureFrame();
    this.bindPanelSize();
    this.fitContentArea();
  }

  public onResume(): void {
    this.ensureFrame();
    this.bindPanelSize();
    this.fitContentArea();
  }

  private bindMessages(): void {
    if (this.messagesBound) {
      return;
    }
    this.messagesBound = true;
    window.addEventListener("message", (ev: MessageEvent): void => {
      const data = ev.data as { type?: string } | null;
      if (!data || typeof data.type !== "string") {
        return;
      }
      if (data.type === "skycareer-ready") {
        this.confirmed = true;
        this.markReady();
      } else if (data.type === "skycareer-lost") {
        // The page lost the app for a while (app closed): show the note and reload with backoff.
        this.ready = false;
        this.confirmed = false;
        this.showWaiting(true);
        this.startRetry(RELOAD_MIN_MS);
      }
    });
  }

  private ensureFrame(): void {
    const root = this.rootRef.instance;
    if (this.frame || !root) {
      return;
    }
    const frame = document.createElement("iframe");
    frame.className = "skycareer-efb-frame";
    frame.src = clientUrl();
    frame.addEventListener("load", (): void => this.onFrameLoad());
    root.appendChild(frame);
    this.frame = frame;
    this.startRetry(RELOAD_MIN_MS);
  }

  private onFrameLoad(): void {
    if (this.confirmed) {
      return;
    }
    if (this.confirmTimer !== null) {
      window.clearTimeout(this.confirmTimer);
    }
    this.confirmTimer = window.setTimeout((): void => {
      this.confirmTimer = null;
      if (!this.confirmed) {
        this.ready = false;
        this.startRetry(this.reloadDelay);
      }
    }, CONFIRM_MS);
  }

  private markReady(): void {
    if (this.ready) {
      return;
    }
    this.ready = true;
    this.stopRetry();
    this.showWaiting(false);
  }

  private showWaiting(show: boolean): void {
    if (this.waitRef.instance) {
      this.waitRef.instance.style.display = show ? "" : "none";
    }
    if (this.frame) {
      this.frame.style.visibility = show ? "hidden" : "visible";
    }
  }

  private startRetry(fromDelay: number): void {
    if (this.ready || this.reloadTimer !== null) {
      return;
    }
    this.reloadCount = 0;
    this.reloadDelay = fromDelay;
    if (this.waitTextRef.instance) {
      this.waitTextRef.instance.textContent = "Connecting to SkyCareer...";
    }
    this.scheduleReload();
  }

  private scheduleReload(): void {
    this.reloadTimer = window.setTimeout((): void => {
      this.reloadTimer = null;
      if (this.ready) {
        return;
      }
      this.reloadCount++;
      if (this.reloadCount === 3 && this.waitTextRef.instance) {
        this.waitTextRef.instance.textContent = "SkyCareer is not reachable. Start the SkyCareer app on this PC.";
      }
      if (this.frame) {
        this.frame.src = clientUrl() + "?t=" + Date.now();
      }
      this.reloadDelay = Math.min(RELOAD_MAX_MS, Math.round(this.reloadDelay * 1.6));
      this.scheduleReload();
    }, this.reloadDelay);
  }

  private stopRetry(): void {
    if (this.reloadTimer !== null) {
      window.clearTimeout(this.reloadTimer);
      this.reloadTimer = null;
    }
    if (this.confirmTimer !== null) {
      window.clearTimeout(this.confirmTimer);
      this.confirmTimer = null;
    }
  }

  /** In the 2D panel window.inner* is the whole EFB screen, so pin the frame to the panel size. */
  private bindPanelSize(): void {
    if (this.panelBound) {
      return;
    }
    const ps = (window as unknown as { PanelSize?: PanelSizeGlobal }).PanelSize;
    if (!ps || !ps.width || !ps.height) {
      return;
    }
    this.panelBound = true;
    const apply = (): void => {
      const f = this.frame;
      if (!f) {
        return;
      }
      const w = ps.width.get();
      const h = ps.height.get();
      if (w > 0) {
        f.style.width = w + "px";
      }
      if (h > 0) {
        f.style.height = h + "px";
      }
      this.fitContentArea();
    };
    ps.width.sub(apply, true);
    ps.height.sub(apply, true);
  }

  /** Fit the frame between the EFB's status bar and its dock. */
  private fitContentArea(): void {
    const run = (): void => {
      const f = this.frame;
      const root = this.rootRef.instance;
      if (!f || !root) {
        return;
      }
      const g = root.getBoundingClientRect();
      if (g.height <= 0) {
        return;
      }
      let top = 0;
      let bottom = g.height;
      const header = document.querySelector(".efb-header") as HTMLElement | null;
      if (header) {
        const hr = header.getBoundingClientRect();
        if (hr.height > 0 && hr.bottom > g.top && hr.bottom < g.bottom) {
          top = hr.bottom - g.top;
        }
      }
      const dock = document.querySelector("dock, .dock") as HTMLElement | null;
      if (dock) {
        const dr = dock.getBoundingClientRect();
        if (dr.height > 0 && dr.top > g.top && dr.top < g.bottom) {
          bottom = dr.top - g.top;
        }
      }
      f.style.top = Math.round(top) + "px";
      f.style.height = Math.round(Math.max(0, bottom - top)) + "px";
    };
    if (typeof window.requestAnimationFrame === "function") {
      window.requestAnimationFrame(run);
    } else {
      run();
    }
  }
}

class SkyCareerEfb extends App {
  public get name(): string {
    return "SkyCareer";
  }

  public get internalName(): string {
    return "SkyCareerEfb";
  }

  public get icon(): string {
    return `${BASE_URL}/Assets/app-icon.svg`;
  }

  public BootMode = AppBootMode.HOT;
  public SuspendMode = AppSuspendMode.SLEEP;

  public get compatibleAircraftModels(): string[] | undefined {
    return undefined;
  }

  public render(): TVNode<SkyCareerEfbView> {
    return <SkyCareerEfbView bus={this.bus} />;
  }
}

Efb.use(SkyCareerEfb);
