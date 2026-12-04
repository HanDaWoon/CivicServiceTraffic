/*!
 * Cities: Skylines II UI Module
 *
 * Id: CivicServiceTraffic
 * Author: CivicServiceTraffic
 * Version: 2.2.0
 * Dependencies:
 */
const { createElement: h, useState } = window.React;
const { bindValue, useValue, trigger } = window["cs2/api"];
const { LocalizedEntityName } = window["cs2/l10n"];
const status = bindValue("CivicServiceTraffic", "requests", null);
const selected = bindValue("selectedInfo", "selectedEntity", null);
const kinds = { hearse: "영구차", ambulance: "구급차", garbage: "쓰레기 수거", mail: "우편 수거·배달",
    mailbox: "우체통 수거", fire: "소방 출동", police: "경찰 출동", patrol: "경찰 순찰" };
const states = { waiting: "배차 대기", cooldown: "재시도 대기", failed: "경로 탐색 실패",
    facility: "담당 시설 배정", vehicle: "차량 배정", arrived: "현장 도착", onboard: "장례시설 이송 중",
    warning: "적체 경고 · 전용 수거 요청 대기", route: "순회 경로에 등록", routeFirst: "차량 배차표 첫 순번",
    routeScheduled: "차량 배차 순번 대기", routeUnconfirmed: "배차 기록 · 현재 차량 미확인" };

function timestamp(t) {
    if (!t) return "다음 관측 대기";
    const elapsed = t.minutes;
    const hours = Math.floor(elapsed / 60);
    const age = elapsed < 1 ? "방금" : hours ? hours + "시간 " + elapsed % 60 + "분 전" : elapsed + "분 전";
    return t.clock + " · " + age;
}

function name(value) { return h(LocalizedEntityName, { value }); }
function field(label, value) {
    return h("div", { className: "cst-field" }, h("span", { className: "cst-label" }, label), h("span", null, value));
}

function RequestRow({ row }) {
    const vehicle = row.vehicle;
    return h("div", { className: "cst-row" },
        h("div", { className: "cst-row-title" }, h("strong", null, kinds[row.kind] + (row.shared ? " · 순회 요청" : "")),
            h("span", { className: "cst-state" }, states[row.state])),
        row.person && field("대상", name(row.person)),
        row.state !== "warning" && field(row.shared ? "순회 요청 최초 관측" : "요청 최초 관측", row.since ? timestamp(row.since) : "기록 없음"),
        row.shared && !row.mailCollect && !row.mailDeliver && field("이 건물 대기 시작", "기록 없음"),
        row.mailCollect && field(row.shared ? "이 건물 수거 적체 관측" : "수거 적체 관측", timestamp(row.mailCollect)),
        row.mailDeliver && field(row.shared ? "이 건물 배달 적체 관측" : "배달 적체 관측", timestamp(row.mailDeliver)),
        row.failures > 0 && field(row.shared ? "순회 배차 실패" : "배차 실패", row.failures + "회" +
            (row.dispatchFailure ? " · 최근 증가 " + timestamp(row.dispatchFailure) : " · 발생 시각 미확인")),
        row.pathFailure && field(row.shared ? "순회 경로 실패 관측" : "최근 경로 실패 관측", timestamp(row.pathFailure)),
        !row.pathFailure && row.failedNow && field(row.shared ? "순회 경로 탐색" : "최근 경로 탐색", "실패 상태 · 발생 시각 미확인"),
        row.facility && field(row.shared ? "순회 담당 시설" : "담당 시설", name(row.facility)),
        vehicle && h("div", { className: "cst-vehicle" },
            field(row.state === "routeScheduled" ? "예정된 순회 차량" : row.shared ? "순회 차량" : "배차 차량",
                vehicle.name ? name(vehicle.name) : "차량 #" + vehicle.index),
            field("현재 위치", (vehicle.distance == null ? "" : "건물까지 직선 " + vehicle.distance + "m · ") +
                "X " + vehicle.x + ", Z " + vehicle.z),
            h("button", { type: "button", className: "cst-follow",
                onClick: () => trigger("CivicServiceTraffic", "follow", vehicle.index, vehicle.version) }, "차량 따라가기")));
}

function RequestList() {
    const data = useValue(status);
    const entity = useValue(selected);
    if (!data || !entity || data.site !== entity.index || data.version !== entity.version)
        return h("div", { className: "cst-empty" }, "요청 확인 중…");
    if (!data.rows.length) return h("div", { className: "cst-empty" }, "현재 이 건물에 접수된 요청이 없습니다.");
    return h("div", { className: "cst-list" }, data.rows.map((row, i) =>
        h(RequestRow, { key: row.kind + "-" + row.id + "-" + i, row })));
}

function RequestStatus() {
    const [open, setOpen] = useState(true);
    return h("section", { className: "cst-section", "aria-label": "공공서비스 요청" },
        h("button", { type: "button", className: "cst-header", "aria-expanded": open,
            onClick: () => setOpen(!open) }, h("strong", null, "공공서비스 요청"),
            h("span", { "aria-hidden": true }, open ? "▴" : "▾")),
        open && h(RequestList));
}

export default function register(registry) {
    registry.extend("game-ui/game/components/selected-info-panel/selected-info-sections/selected-info-sections.tsx",
        "selectedInfoSectionComponents", sections => {
            sections["CivicServiceTraffic.RequestStatusSection"] = RequestStatus;
            return sections;
        });
}
export const hasCSS = true;
