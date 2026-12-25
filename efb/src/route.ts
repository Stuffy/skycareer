import { FlightPlanRoute, FlightPlanRouteEnrouteLeg, FlightPlanRouteManager, FlightPlanRouteUtils, IcaoValue } from "@microsoft/msfs-sdk";

/** The tracked job's route from the app (GET /api/route). */
export interface JobRoute {
  departure: string | null;
  destination: string | null;
  vfr: boolean;
  cruiseAltitudeFt: number;
  points: { name: string; lat: number; lon: number }[];
}

export type RouteTarget = "efb" | "avionics";

/** Reported to the app (POST /api/route-result); before/after are what the EFB really holds. */
export interface RouteResult {
  target: RouteTarget;
  ok: boolean;
  kept: number;
  total: number;
  method: string;
  error: string | null;
  before: string | null;
  after: string | null;
}

/** How long the EFB gets to take a route over before it is read back. */
const SETTLE_MS = 1000;
const TIMEOUT_MS = 12000;
/** How long getManager() gets: it waits for the view's game state, which the EFB's view may not have. */
const MANAGER_MS = 3000;

/** The calls used of the SDK's FlightPlanRouteManager. */
interface RouteApi {
  getEfbRoute(): Promise<FlightPlanRoute>;
  saveEfbRoute(route: FlightPlanRoute): Promise<unknown>;
  sendRouteToEfb(route: FlightPlanRoute): Promise<unknown>;
  sendRouteToAvionics(route: FlightPlanRoute): Promise<unknown>;
}

interface ViewListener {
  call(name: string, ...args: unknown[]): Promise<unknown>;
}

declare function RegisterViewListener(name: string, callback?: () => void): ViewListener;

let directApi: Promise<RouteApi> | null = null;

/** The same calls on MSFS' listener without the SDK's manager. */
function connectDirectly(): Promise<RouteApi> {
  if (!directApi) {
    directApi = new Promise((resolve) => {
      const listener = RegisterViewListener("JS_LISTENER_PLANNEDROUTE", () => resolve({
        getEfbRoute: () => listener.call("GET_EFB_ROUTE") as Promise<FlightPlanRoute>,
        saveEfbRoute: (route) => listener.call("SAVE_EFB_ROUTE", route),
        sendRouteToEfb: (route) => listener.call("SEND_ROUTE_TO_EFB", route),
        sendRouteToAvionics: (route) => listener.call("SEND_ROUTE_TO_AVIONICS", route),
      }));
    });
  }
  return directApi;
}

async function connect(result: RouteResult): Promise<RouteApi> {
  try {
    const manager = await Promise.race([FlightPlanRouteManager.getManager(), wait(MANAGER_MS)]);
    if (manager) {
      return manager;
    }
  } catch (e) {
    // The manager needs parts of an instrument's view that the EFB may lack.
  }
  result.method = "direct: ";
  return connectDirectly();
}

function airport(ident: string | null): IcaoValue {
  return { __Type: "JS_ICAO", type: ident ? "A" : "", region: "", airport: "", ident: ident || "" };
}

function altitude(feet: number): FlightPlanRoute["cruiseAltitude"] {
  const a = FlightPlanRouteUtils.emptyAltitude();
  a.altitude = feet;
  return a;
}

export function buildRoute(job: JobRoute): FlightPlanRoute {
  const route = FlightPlanRouteUtils.emptyRoute();
  route.departureAirport = airport(job.departure);
  route.destinationAirport = airport(job.destination);
  route.isVfr = job.vfr;
  route.cruiseAltitude = altitude(job.cruiseAltitudeFt);
  route.enroute = job.points.map((p): FlightPlanRouteEnrouteLeg => {
    const leg = FlightPlanRouteUtils.emptyEnrouteLeg();
    leg.hasLatLon = true;
    leg.lat = p.lat;
    leg.lon = p.lon;
    leg.name = p.name;
    return leg;
  });
  return route;
}

/** The job's waypoints found in a route (within about 0.6 nm, since the EFB may round). */
export function countKept(job: JobRoute, route: FlightPlanRoute | null | undefined): number {
  const legs = (route && route.enroute) || [];
  return job.points.filter((p) => legs.some((l) => Math.abs(l.lat - p.lat) < 0.01 && Math.abs(l.lon - p.lon) < 0.01)).length;
}

function wait(ms: number): Promise<void> {
  return new Promise((resolve) => window.setTimeout(resolve, ms));
}

function text(value: unknown): string {
  try {
    return JSON.stringify(value);
  } catch (e) {
    return String(value);
  }
}

async function run(job: JobRoute, target: RouteTarget, result: RouteResult): Promise<void> {
  if (!FlightPlanRouteUtils) {
    throw new Error("this MSFS version has no planned route API");
  }
  const manager = await connect(result);
  const via = result.method;
  const route = buildRoute(job);
  const before = await manager.getEfbRoute();
  result.before = text(before);

  if (target === "avionics") {
    // Skips the EFB's own "send to avionics", which loses coordinate waypoints of VFR plans.
    result.method = via + "sendRouteToAvionics";
    await manager.sendRouteToAvionics(route);
    result.after = text(route);
    result.kept = job.points.length;
    result.ok = true;
    return;
  }

  result.method = via + "saveEfbRoute";
  await manager.saveEfbRoute(route);
  await wait(SETTLE_MS);
  let after = await manager.getEfbRoute();
  if (!holds(job, after)) {
    result.method = via + "saveEfbRoute, sendRouteToEfb";
    await manager.sendRouteToEfb(route);
    await wait(SETTLE_MS);
    after = await manager.getEfbRoute();
  }
  result.after = text(after);
  result.kept = countKept(job, after);
  result.ok = sameEnds(job, after);
  if (!result.ok) {
    result.error = "the EFB holds another route";
  }
}

function sameEnds(job: JobRoute, route: FlightPlanRoute | null | undefined): boolean {
  return !!route && !!route.departureAirport && !!route.destinationAirport
    && route.departureAirport.ident.trim() === (job.departure || "") && route.destinationAirport.ident.trim() === (job.destination || "");
}

function holds(job: JobRoute, route: FlightPlanRoute | null | undefined): boolean {
  return sameEnds(job, route) && countKept(job, route) === job.points.length;
}

/** Hands the route to MSFS; never rejects, errors end up in the result. */
export async function handOver(job: JobRoute, target: RouteTarget, timeoutMs = TIMEOUT_MS): Promise<RouteResult> {
  const result: RouteResult = { target, ok: false, kept: 0, total: job.points.length, method: "", error: null, before: null, after: null };
  let timer = 0;
  const timeout = new Promise<void>((_, reject) => {
    timer = window.setTimeout(() => reject(new Error("MSFS didn't answer in time")), timeoutMs);
  });
  try {
    await Promise.race([run(job, target, result), timeout]);
  } catch (e) {
    result.ok = false;
    result.error = e instanceof Error ? e.message : String(e);
  }
  window.clearTimeout(timer);
  // A copy: after a timeout the run may still go on and change its result.
  return { ...result };
}
