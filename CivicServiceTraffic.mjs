/*!
 * Cities: Skylines II UI Module
 *
 * Id: CivicServiceTraffic
 * Author: CivicServiceTraffic
 * Version: 2.3.0
 * Dependencies:
 */
const { createElement: h, useState } = window.React;
const { bindValue, useValue, trigger } = window["cs2/api"];
const { LocalizedEntityName } = window["cs2/l10n"];
const status = bindValue("CivicServiceTraffic", "requests", null);
const selected = bindValue("selectedInfo", "selectedEntity", null);
const locale = bindValue("app", "activeLocale", "en-US");
const ko = {
    kinds: { hearse: "영구차", ambulance: "구급차", garbage: "쓰레기 수거", mail: "우편 수거·배달",
    mailbox: "우체통 수거", fire: "소방 출동", police: "경찰 출동", patrol: "경찰 순찰" },
    states: { waiting: "배차 대기", cooldown: "재시도 대기", failed: "경로 탐색 실패",
    facility: "담당 시설 배정", vehicle: "차량 배정", arrived: "현장 도착", onboard: "장례시설 이송 중",
    warning: "적체 경고 · 전용 수거 요청 대기", route: "순회 경로에 등록", routeFirst: "차량 배차표 첫 순번",
    routeScheduled: "차량 배차 순번 대기", routeUnconfirmed: "배차 기록 · 현재 차량 미확인" },
    title: "공공서비스 요청", loading: "요청 확인 중…", empty: "현재 이 건물에 접수된 요청이 없습니다.",
    route: "순회 요청", person: "대상", first: "요청 최초 관측", routeFirst: "순회 요청 최초 관측",
    unknown: "기록 없음", buildingWait: "이 건물 대기 시작", pickUp: "수거 적체 관측", deliver: "배달 적체 관측",
    sitePickUp: "이 건물 수거 적체 관측", siteDeliver: "이 건물 배달 적체 관측", failures: "배차 실패",
    routeFailures: "순회 배차 실패", failureCount: n => n + "회", lastIncrease: "최근 증가", timeUnknown: "발생 시각 미확인",
    pathFailure: "최근 경로 실패 관측", routePathFailure: "순회 경로 실패 관측", path: "최근 경로 탐색",
    routePath: "순회 경로 탐색", failed: "실패 상태", facility: "담당 시설", routeFacility: "순회 담당 시설",
    vehicle: "배차 차량", routeVehicle: "순회 차량", scheduled: "예정된 순회 차량", unnamedVehicle: "차량 #",
    location: "현재 위치", distance: m => "건물까지 직선 " + m + "m", follow: "차량 따라가기",
    now: "방금", age: (h, m) => (h ? h + "시간 " : "") + m + "분 전"
};
const en = {
    kinds: { hearse: "Hearse", ambulance: "Ambulance", garbage: "Garbage collection", mail: "Mail collection and delivery",
        mailbox: "Mailbox collection", fire: "Fire response", police: "Police response", patrol: "Police patrol" },
    states: { waiting: "Awaiting dispatch", cooldown: "Waiting to retry", failed: "Pathfinding failed",
        facility: "Facility assigned", vehicle: "Vehicle assigned", arrived: "At the scene", onboard: "En route to deathcare facility",
        warning: "Backlog warning · awaiting collection request", route: "On a collection route", routeFirst: "First in vehicle queue",
        routeScheduled: "Queued for vehicle", routeUnconfirmed: "Dispatch recorded · vehicle unconfirmed" },
    title: "Public service requests", loading: "Checking requests…", empty: "No active service requests at this building.",
    route: "Shared route", person: "Citizen", first: "Request first seen", routeFirst: "Route request first seen",
    unknown: "No record", buildingWait: "Building wait began", pickUp: "Collection backlog first seen", deliver: "Delivery backlog first seen",
    sitePickUp: "Collection backlog here", siteDeliver: "Delivery backlog here", failures: "Dispatch failures",
    routeFailures: "Route dispatch failures", failureCount: n => String(n), lastIncrease: "last increase", timeUnknown: "time unknown",
    pathFailure: "Last path failure seen", routePathFailure: "Route path failure seen", path: "Latest path search",
    routePath: "Route path search", failed: "Failed", facility: "Assigned facility", routeFacility: "Route facility",
    vehicle: "Assigned vehicle", routeVehicle: "Route vehicle", scheduled: "Scheduled route vehicle", unnamedVehicle: "Vehicle #",
    location: "Current position", distance: m => m + " m from building (straight line)", follow: "Follow vehicle",
    now: "just now", age: (h, m) => (h ? h + "h " : "") + m + "m ago"
};

function timestamp(t, labels) {
    const elapsed = t.minutes;
    const hours = Math.floor(elapsed / 60);
    const age = elapsed < 1 ? labels.now : labels.age(hours, elapsed % 60);
    return t.clock + " · " + age;
}

function name(value) { return h(LocalizedEntityName, { value }); }
function field(label, value) {
    return h("div", { className: "cst-field" }, h("span", { className: "cst-label" }, label), h("span", null, value));
}

function RequestRow({ row, labels }) {
    const vehicle = row.vehicle;
    return h("div", { className: "cst-row" },
        h("div", { className: "cst-row-title" }, h("strong", null, labels.kinds[row.kind] + (row.shared ? " · " + labels.route : "")),
            h("span", { className: "cst-state" }, labels.states[row.state])),
        row.person && field(labels.person, name(row.person)),
        row.state !== "warning" && field(row.shared ? labels.routeFirst : labels.first, row.since ? timestamp(row.since, labels) : labels.unknown),
        row.shared && !row.mailCollect && !row.mailDeliver && field(labels.buildingWait, labels.unknown),
        row.mailCollect && field(row.shared ? labels.sitePickUp : labels.pickUp, timestamp(row.mailCollect, labels)),
        row.mailDeliver && field(row.shared ? labels.siteDeliver : labels.deliver, timestamp(row.mailDeliver, labels)),
        row.failures > 0 && field(row.shared ? labels.routeFailures : labels.failures, labels.failureCount(row.failures) + " · " +
            (row.dispatchFailure ? labels.lastIncrease + " " + timestamp(row.dispatchFailure, labels) : labels.timeUnknown)),
        row.pathFailure && field(row.shared ? labels.routePathFailure : labels.pathFailure, timestamp(row.pathFailure, labels)),
        !row.pathFailure && row.failedNow && field(row.shared ? labels.routePath : labels.path, labels.failed + " · " + labels.timeUnknown),
        row.facility && field(row.shared ? labels.routeFacility : labels.facility, name(row.facility)),
        vehicle && h("div", { className: "cst-vehicle" },
            field(row.state === "routeScheduled" ? labels.scheduled : row.shared ? labels.routeVehicle : labels.vehicle,
                vehicle.name ? name(vehicle.name) : labels.unnamedVehicle + vehicle.index),
            field(labels.location, (vehicle.distance == null ? "" : labels.distance(vehicle.distance) + " · ") +
                "X " + vehicle.x + ", Z " + vehicle.z),
            h("button", { type: "button", className: "cst-follow",
                onClick: () => trigger("CivicServiceTraffic", "follow", vehicle.index, vehicle.version) }, labels.follow)));
}

function RequestList({ labels }) {
    const data = useValue(status);
    const entity = useValue(selected);
    if (!data || !entity || data.site !== entity.index || data.version !== entity.version)
        return h("div", { className: "cst-empty" }, labels.loading);
    if (!data.rows.length) return h("div", { className: "cst-empty" }, labels.empty);
    return h("div", { className: "cst-list" }, data.rows.map((row, i) =>
        h(RequestRow, { key: row.kind + "-" + row.id + "-" + i, row, labels })));
}

function RequestStatus() {
    const [open, setOpen] = useState(true);
    const labels = /^ko(?:-|$)/i.test(useValue(locale)) ? ko : en;
    return h("section", { className: "cst-section", "aria-label": labels.title },
        h("button", { type: "button", className: "cst-header", "aria-expanded": open,
            onClick: () => setOpen(!open) }, h("strong", null, labels.title),
            h("span", { "aria-hidden": true }, open ? "▴" : "▾")),
        open && h(RequestList, { labels }));
}

export default function register(registry) {
    registry.extend("game-ui/game/components/selected-info-panel/selected-info-sections/selected-info-sections.tsx",
        "selectedInfoSectionComponents", sections => {
            sections["CivicServiceTraffic.RequestStatusSection"] = RequestStatus;
            return sections;
        });
}
export const hasCSS = true;
