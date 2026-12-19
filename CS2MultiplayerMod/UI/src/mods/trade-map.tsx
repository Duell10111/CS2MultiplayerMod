import { useValue } from "cs2/api";
import { CSSProperties, useEffect, useMemo, useState } from "react";
import { parseArray, useT } from "mods/ui-helpers";
import { tradeCities$ } from "mods/trade-cities";
import { amount, parseState, resourceColor, resourceName, TradeState, tradeState$ } from "mods/trade-panel";

// The map's own coordinate space, in rem.
const W = 400;
const H = 190;
const CX = W / 2;
const CY = 92;
const RX = 150;
const RY = 66;
const NODE = 14;
const DOTS = 3;
// Phase step per animation tick: a dot crosses its line in about two seconds.
const TICK_MS = 50;
const STEP = 0.025;

interface MapCity {
    id: number;
    player: string;
    city: string;
    local: boolean;
}

/** All deliveries from one city to another in the last settlement. */
interface Route {
    from: number;
    to: number;
    value: number;
    parts: { r: number; amount: number; value: number }[];
    color: string;
}

const format = (text: string, ...args: (string | number)[]) =>
    args.reduce<string>((acc, arg, i) => acc.split("{" + i + "}").join(String(arg)), text);

const s: Record<string, CSSProperties> = {
    box: {
        position: "relative",
        flexShrink: 0,
        marginTop: "8rem",
        marginBottom: "10rem",
        padding: "14rem 10rem 8rem 10rem",
        border: "1rem solid rgba(153, 211, 233, 0.3)",
        borderRadius: "4rem",
    },
    legend: {
        position: "absolute",
        top: "-9rem",
        left: "50%",
        transform: "translateX(-50%)",
        padding: "0 12rem",
        backgroundColor: "#223141",
        color: "#4ac0f0",
        fontSize: "13rem",
        lineHeight: "18rem",
        whiteSpace: "nowrap",
    },
    map: { position: "relative", width: W + "rem", height: H + "rem", alignSelf: "center", marginLeft: "auto", marginRight: "auto" },
    node: {
        position: "absolute",
        width: NODE + "rem",
        height: NODE + "rem",
        borderRadius: "50%",
        borderWidth: "2rem",
        borderStyle: "solid",
        borderColor: "#ffffff",
    },
    label: {
        position: "absolute",
        width: "130rem",
        textAlign: "center",
        fontSize: "11.5rem",
        lineHeight: "14rem",
        color: "#ffffff",
        overflow: "hidden",
        textOverflow: "ellipsis",
        whiteSpace: "nowrap",
    },
    line: { position: "absolute", transformOrigin: "0 50%", opacity: 0.45, borderRadius: "2rem" },
    dot: { position: "absolute", width: "7rem", height: "7rem", borderRadius: "50%" },
    row: { display: "flex", alignItems: "flex-start", fontSize: "12rem", color: "rgba(255, 255, 255, 0.85)", marginTop: "4rem" },
    swatch: { width: "8rem", height: "8rem", borderRadius: "50%", marginRight: "7rem", marginTop: "4rem", flexShrink: 0 },
    note: { fontSize: "11.5rem", color: "rgba(255, 255, 255, 0.55)", marginTop: "4rem", textAlign: "center" },
};

/** Where each city sits: this city at the bottom, the others around an ellipse. */
const layout = (cities: MapCity[]) => {
    const local = cities.findIndex(c => c.local);
    const ordered = local > 0 ? [cities[local], ...cities.filter((_, i) => i !== local)] : cities;
    const pos = new Map<number, { x: number; y: number }>();
    ordered.forEach((city, i) => {
        const angle = Math.PI / 2 + (2 * Math.PI * i) / ordered.length;
        pos.set(city.id, { x: CX + RX * Math.cos(angle), y: CY + RY * Math.sin(angle) });
    });
    return pos;
};

const routesOf = (state: TradeState | null) => {
    const routes = new Map<string, Route>();
    for (const link of state?.links ?? []) {
        if (!(link.amount > 0)) continue;
        const key = link.from + ">" + link.to;
        let route = routes.get(key);
        if (!route) {
            route = { from: link.from, to: link.to, value: 0, parts: [], color: "" };
            routes.set(key, route);
        }
        route.value += link.value;
        route.parts.push({ r: link.r, amount: link.amount, value: link.value });
    }
    const list = [...routes.values()];
    for (const route of list) {
        // Most valuable first; utilities before goods when no price moved.
        route.parts.sort((a, b) => b.value - a.value || a.r - b.r);
        route.color = resourceColor(route.parts[0].r);
    }
    return list;
};

/**
 * The trade view's region map: every city as a node, every delivery of the last settlement as a line from
 * seller to buyer with dots moving along it, thicker for more money moved, colored by its main resource.
 */
export const TradeMap = () => {
    const t = useT();
    const stateJson = useValue(tradeState$);
    const state = useMemo(() => parseState(stateJson), [stateJson]);
    const citiesJson = useValue(tradeCities$);
    const cities = useMemo(() => parseArray<MapCity>(citiesJson), [citiesJson]);
    const routes = useMemo(() => routesOf(state), [state]);
    const [phase, setPhase] = useState(0);

    const moving = routes.length > 0;
    useEffect(() => {
        if (!moving) return;
        const id = setInterval(() => setPhase(p => (p + STEP) % 1), TICK_MS);
        return () => clearInterval(id);
    }, [moving]);

    if (!state || cities.length < 2) return null;

    const pos = layout(cities);
    const byId = new Map(cities.map(c => [c.id, c]));
    const name = (id: number) => {
        const c = byId.get(id);
        if (!c) return "?";
        return c.local ? t("CS2MP.UI.TradeMap.You", "You") : c.city || c.player;
    };
    const shown = routes.filter(r => pos.has(r.from) && pos.has(r.to));
    const maxValue = Math.max(0, ...shown.map(r => r.value));

    return (
        <div style={s.box}>
            <div style={s.legend}>{t("CS2MP.UI.TradeMap.Header", "Trade in the region")}</div>
            <div style={s.map}>
                {shown.map(route => {
                    const a = pos.get(route.from)!;
                    const b = pos.get(route.to)!;
                    // Both directions between two cities: keep the lines apart.
                    const twoWay = shown.some(o => o.from === route.to && o.to === route.from);
                    const dx = b.x - a.x;
                    const dy = b.y - a.y;
                    const length = Math.max(1, Math.sqrt(dx * dx + dy * dy));
                    const shift = twoWay ? 5 : 0;
                    const ox = (-dy / length) * shift;
                    const oy = (dx / length) * shift;
                    const thickness = maxValue > 0 ? 2 + (4 * route.value) / maxValue : 3;
                    const angle = (Math.atan2(dy, dx) * 180) / Math.PI;
                    const key = route.from + ">" + route.to;
                    const dots = [];
                    for (let k = 0; k < DOTS; k++) {
                        const p = (phase + k / DOTS) % 1;
                        dots.push(
                            <div key={key + k} style={{
                                ...s.dot,
                                backgroundColor: route.color,
                                left: a.x + ox + dx * p - 3.5 + "rem",
                                top: a.y + oy + dy * p - 3.5 + "rem",
                            }} />,
                        );
                    }
                    return [
                        <div key={key} style={{
                            ...s.line,
                            backgroundColor: route.color,
                            left: a.x + ox + "rem",
                            top: a.y + oy - thickness / 2 + "rem",
                            width: length + "rem",
                            height: thickness + "rem",
                            transform: "rotate(" + angle + "deg)",
                        }} />,
                        ...dots,
                    ];
                })}
                {cities.map(city => {
                    const p = pos.get(city.id)!;
                    const below = p.y >= CY;
                    return [
                        <div key={"n" + city.id} style={{
                            ...s.node,
                            left: p.x - NODE / 2 + "rem",
                            top: p.y - NODE / 2 + "rem",
                            backgroundColor: city.local ? "#4ac0f0" : "#223141",
                        }} />,
                        <div key={"l" + city.id} style={{
                            ...s.label,
                            left: p.x - 65 + "rem",
                            top: (below ? p.y + NODE / 2 + 2 : p.y - NODE / 2 - 16) + "rem",
                            color: city.local ? "#4ac0f0" : "#ffffff",
                        }}>
                            {city.city || city.player}
                        </div>,
                    ];
                })}
            </div>
            {shown.length === 0
                ? <div style={s.note}>{t("CS2MP.UI.TradeMap.None",
                    "The last settlement moved nothing between the cities.")}</div>
                : shown.map(route => (
                    <div key={"r" + route.from + ">" + route.to} style={s.row}>
                        <div style={{ ...s.swatch, backgroundColor: route.color }} />
                        <div>
                            {format(t("CS2MP.UI.TradeMap.Route", "{0} → {1}: {2}"), name(route.from), name(route.to),
                                route.parts.map(p => resourceName(state, p.r, t) + " " + amount(p.r, p.amount)).join(", "))}
                        </div>
                    </div>
                ))}
            <div style={s.note}>{t("CS2MP.UI.TradeMap.Explain",
                "From the last settlement: who supplied whom, split in proportion to what each city bought.")}</div>
        </div>
    );
};
