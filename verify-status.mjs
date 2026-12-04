import assert from "node:assert/strict";

let data, entity, locale = "ko-KR", expanded = true;
const subscriptions = [], actions = [];
globalThis.window = {
    React: {
        createElement: (type, props, ...children) => ({ type, props: props || {}, children }),
        useState: () => [expanded, v => { expanded = v; }]
    },
    "cs2/api": {
        bindValue: (group, key) => group + "." + key,
        useValue(binding) {
            subscriptions.push(binding);
            if (binding === "app.activeLocale") return locale;
            return binding === "selectedInfo.selectedEntity" ? entity : data;
        },
        trigger: (...args) => actions.push(args)
    },
    "cs2/l10n": { LocalizedEntityName: ({ value }) => value }
};
const { default: register } = await import("./dist/CivicServiceTraffic/CivicServiceTraffic.mjs");
const components = {};
register({ extend(path, key, transform) {
    assert.ok(path.endsWith("/selected-info-sections.tsx"));
    assert.equal(key, "selectedInfoSectionComponents");
    assert.equal(transform(components), components);
} });
const section = components["CivicServiceTraffic.RequestStatusSection"];
assert.equal(typeof section, "function");
function expand(node) {
    if (Array.isArray(node)) return node.map(expand);
    if (node == null || typeof node !== "object") return node;
    if (typeof node.type === "function") return expand(node.type({ ...node.props, children: node.children }));
    return { ...node, children: node.children.map(expand) };
}
function leaves(node) {
    if (Array.isArray(node)) return node.flatMap(leaves);
    return node && typeof node === "object" ? [node, ...leaves(node.children)] : [node];
}
function view() { return leaves(expand(section())); }
function content() { return view().filter(x => typeof x === "string").join(" "); }

entity = { index: 5, version: 1 };
data = { site: 5, version: 1, rows: [] };
assert.match(content(), /접수된 요청이 없습니다/);
const first = { clock: "08:10", minutes: 125 };
data.rows = [
    { kind: "hearse", state: "vehicle", id: 18, person: "김 시민", since: first, failures: 4,
        pathFailure: first, facility: "시립 화장터", vehicle: { index: 7, version: 12, name: "영구차", x: 20, z: -6, distance: 36 } },
    { kind: "mail", state: "facility", id: 19, facility: "우체국", mailCollect: first, mailDeliver: { clock: "10:13", minutes: 2 } }
];
assert.match(content(), /김 시민/);
assert.match(content(), /08:10 · 2시간 5분 전/);
assert.match(content(), /4회 · 발생 시각 미확인/);
assert.match(content(), /최근 경로 실패 관측/);
assert.match(content(), /직선 36m · X 20, Z -6/);
assert.match(content(), /담당 시설 배정/);
assert.match(content(), /배달 적체 관측 10:13 · 2분 전/);
view().find(n => n?.type === "button" && n.children.includes("차량 따라가기")).props.onClick();
assert.deepEqual(actions, [["CivicServiceTraffic", "follow", 7, 12]]);
locale = "en-US";
assert.match(content(), /Public service requests/);
assert.match(content(), /08:10 · 2h 5m ago/);
assert.match(content(), /4 · time unknown/);
assert.match(content(), /36 m from building \(straight line\)/);
assert.match(content(), /Follow vehicle/);
const english = content();
for (locale of ["fr-FR", "ja-JP", undefined]) assert.equal(content(), english);
locale = "ko-KR";
data.rows = [{ kind: "mail", shared: true, state: "route", since: first, id: 29 }];
assert.match(content(), /우편 수거·배달 · 순회 요청/);
assert.match(content(), /순회 요청 최초 관측 08:10/);
assert.match(content(), /이 건물 대기 시작 기록 없음/);
assert.doesNotMatch(content(), /차량 따라가기/);
data.rows[0].vehicle = { index: 20, version: 1, name: "우편차", x: 0, z: 10, distance: 15 };
assert.match(content(), /순회 차량 우편차/);
data.rows[0].state = "routeScheduled";
assert.match(content(), /차량 배차 순번 대기/);
assert.match(content(), /예정된 순회 차량 우편차/);
data.rows[0].state = "routeFirst";
assert.match(content(), /차량 배차표 첫 순번/);
entity.version++;
assert.match(content(), /확인 중/);
assert.doesNotMatch(content(), /김 시민/);
expanded = false;
subscriptions.length = 0;
assert.doesNotMatch(content(), /현재 위치|확인 중/);
assert.deepEqual(subscriptions, ["app.activeLocale"]);
locale = "en-GB";
assert.equal(content(), "Public service requests ▾");
console.log("Passed section registration, Korean, English, language changes, English fallback, selection freshness, timestamps, vehicle tracking, multiple services and collapsed panel checks.");
