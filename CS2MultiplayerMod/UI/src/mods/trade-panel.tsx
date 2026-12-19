import { bindValue, useValue } from "cs2/api";
import { CSSProperties, useMemo } from "react";
import { GROUP, useT } from "mods/ui-helpers";

// Snapshot from TradeRegionSystem.BuildPanelJson; empty outside a trade region.
export const tradeState$ = bindValue<string>(GROUP, "tradeState", "");

export interface TradeCity {
    id?: number;
    name: string;
    player: string;
    local: boolean;
    sold: number[];
    bought: number[];
    money: number;
}

// One seller -> buyer delivery of the last settlement (an estimate, see TradeLinks); amount in display units.
export interface TradeLink {
    from: number;
    to: number;
    r: number;
    amount: number;
    // The regional price advantage this delivery moved: its weight in the trade map.
    value: number;
}

export interface TradeState {
    isHost: boolean;
    period: number;
    nextSettle: number;
    sessionMoney: number;
    lastMoney: number;
    // One entry per trade resource: the three utilities, then the goods (game resource ids).
    resources: string[];
    // Localized goods names; empty for the utilities.
    names?: string[];
    own: { out: number; in: number }[];
    cities: TradeCity[];
    links?: TradeLink[];
}

export const parseState = (json: string): TradeState | null => {
    if (!json) return null;
    try {
        const s = JSON.parse(json);
        return s && Array.isArray(s.own) && Array.isArray(s.cities) ? s as TradeState : null;
    } catch {
        return null;
    }
};

export const RESOURCE = [
    { key: "CS2MP.Trade.Electricity", fallback: "Electricity", color: "#f5d34a", icon: "Media/Game/Icons/Electricity.svg" },
    { key: "CS2MP.Trade.Water", fallback: "Water", color: "#4ac0f0", icon: "Media/Game/Icons/Water.svg" },
    { key: "CS2MP.Trade.Sewage", fallback: "Sewage", color: "#b58a5a", icon: "Media/Game/Icons/Sewage.svg" },
];

const SEWAGE = 2;
// Everything from here on is goods (TradeResources.FirstGoods).
export const FIRST_GOODS = RESOURCE.length;
// Goods rows shown under "your city now", the largest flows first.
const MAX_GOODS_ROWS = 8;
export const GOODS_COLOR = "#8fe08f";

/** A trade resource's name: the utilities from the strings, goods as the game names them. */
export const resourceName = (state: TradeState, r: number, t: (k: string, f: string) => string) => r < FIRST_GOODS
    ? t(RESOURCE[r].key, RESOURCE[r].fallback)
    : state.names?.[r] || state.resources?.[r] || "?";
export const resourceColor = (r: number) => r < FIRST_GOODS ? RESOURCE[r].color : GOODS_COLOR;

const fmt = (n: number) => Math.round(n).toLocaleString();
const num = (n: number) => n.toLocaleString(undefined, {
    maximumFractionDigits: n < 10 ? 2 : n < 100 ? 1 : 0,
});
const ELECTRICITY = 0;
// Average rate, as the info views show it; goods per day.
const rate = (resource: number, n: number) => resource >= FIRST_GOODS
    ? num(n)
    : resource !== ELECTRICITY
        ? num(n) + " m³"
        : n >= 1000 ? num(n / 1000) + " MW" : num(n) + " kW";
// Amount over a settlement period.
export const amount = (resource: number, n: number) => resource >= FIRST_GOODS
    ? num(n)
    : resource !== ELECTRICITY
        ? num(n) + " m³"
        : n >= 1000 ? num(n / 1000) + " MWh" : num(n) + " kWh";
const goodsIcon = (id: string) => "Media/Game/Resources/" + id + ".svg";
const money = (n: number) => (n > 0 ? "+" : n < 0 ? "−" : "±") + "¢" + fmt(Math.abs(n));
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
    caption: {
        color: "#9dc1de",
        fontSize: "11.5rem",
        textTransform: "uppercase",
        marginBottom: "5rem",
        marginTop: "6rem",
        display: "flex",
        justifyContent: "space-between",
    },
    row: { display: "flex", alignItems: "center", marginBottom: "5rem", fontSize: "12.5rem", color: "#ffffff" },
    resName: { width: "105rem", display: "flex", alignItems: "center", flexShrink: 0 },
    icon: { width: "16rem", height: "16rem", marginRight: "6rem" },
    bars: { flex: 1, display: "flex", alignItems: "center", height: "10rem" },
    barHalf: { flex: 1, height: "10rem", backgroundColor: "rgba(0, 0, 0, 0.3)", display: "flex" },
    value: { width: "78rem", textAlign: "right", fontSize: "12rem", color: "rgba(255, 255, 255, 0.85)" },
    cityRow: {
        display: "flex",
        alignItems: "flex-start",
        padding: "6rem 0",
        borderTop: "1rem solid rgba(157, 193, 222, 0.14)",
        fontSize: "12.5rem",
        color: "#ffffff",
    },
    cityName: { width: "105rem", flexShrink: 0, overflow: "hidden", textOverflow: "ellipsis" },
    cityTrades: { flex: 1, color: "rgba(255, 255, 255, 0.8)", fontSize: "12rem", lineHeight: "1.35" },
    cityMoney: { width: "80rem", textAlign: "right", fontWeight: "bold" },
    footer: { fontSize: "11.5rem", color: "rgba(255, 255, 255, 0.55)", marginTop: "6rem", lineHeight: "1.35" },
};

/** One resource: what goes out to the right, what comes in to the left, scaled to the largest flow. */
const FlowRow = ({ index, out, inn, scale, label, icon, color }: {
    index: number; out: number; inn: number; scale: number; label: string; icon: string; color: string;
}) => {
    const t = useT();
    const outPct = scale > 0 ? Math.min(100, (100 * out) / scale) : 0;
    const inPct = scale > 0 ? Math.min(100, (100 * inn) / scale) : 0;
    const sewage = index === SEWAGE;
    return (
        <div style={s.row}>
            <div style={s.resName}>
                <img src={icon} style={s.icon} />
                <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{label}</span>
            </div>
            <div style={s.value}>{rate(index, inn)}</div>
            <div style={s.bars}>
                <div style={{ ...s.barHalf, justifyContent: "flex-end", marginLeft: "6rem" }}>
                    <div style={{ width: inPct + "%", backgroundColor: "rgba(255, 138, 122, 0.85)" }} />
                </div>
                <div style={{ width: "2rem", height: "14rem", backgroundColor: "rgba(255,255,255,0.5)" }} />
                <div style={{ ...s.barHalf, marginRight: "6rem" }}>
                    <div style={{ width: outPct + "%", backgroundColor: color }} />
                </div>
            </div>
            <div style={{ ...s.value, textAlign: "left" }}>{rate(index, out)}</div>
            <div style={{ width: "60rem", fontSize: "10.5rem", color: "rgba(255,255,255,0.5)" }}>
                {sewage ? t("CS2MP.UI.Trade.Capacity", "spare") : ""}
            </div>
        </div>
    );
};

const describeCity = (city: TradeCity, names: string[], t: (k: string, f: string) => string) => {
    const parts: string[] = [];
    const count = Math.min(names.length, city.sold.length, city.bought.length);
    for (let r = 0; r < count; r++) {
        const sewage = r === SEWAGE;
        if (city.sold[r] > 0)
            parts.push(format(t(sewage ? "CS2MP.Trade.SewageTaken" : "CS2MP.Trade.Sold",
                sewage ? "treated {1} {0} of other cities" : "{1} {0} sold"), names[r], amount(r, city.sold[r])));
        if (city.bought[r] > 0)
            parts.push(format(t(sewage ? "CS2MP.Trade.SewageHanded" : "CS2MP.Trade.Bought",
                sewage ? "{1} {0} treated by other cities" : "{1} {0} bought"), names[r], amount(r, city.bought[r])));
    }
    return parts.length > 0 ? parts.join(", ") : "–";
};

/** The hub's trade view: this city's live flows, the last settlement per city, and the session total. */
export const TradePanel = () => {
    const t = useT();
    const json = useValue(tradeState$);
    const state = useMemo(() => parseState(json), [json]);
    if (!state) return null;

    const names = state.own.map((_, r) => r < FIRST_GOODS
        ? t(RESOURCE[r].key, RESOURCE[r].fallback)
        : state.names?.[r] || state.resources?.[r] || "?");
    const utilities = state.own.slice(0, FIRST_GOODS);
    const scale = Math.max(1, ...utilities.map(f => Math.max(f.out, f.in)));
    const capital = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);
    const goods = state.own
        .map((flow, r) => ({ flow, r }))
        .filter(g => g.r >= FIRST_GOODS && (g.flow.out > 0 || g.flow.in > 0))
        .sort((a, b) => Math.max(b.flow.out, b.flow.in) - Math.max(a.flow.out, a.flow.in))
        .slice(0, MAX_GOODS_ROWS);
    const goodsScale = Math.max(1, ...goods.map(g => Math.max(g.flow.out, g.flow.in)));

    return (
        <div style={s.box}>
            <div style={s.legend}>{t("CS2MP.UI.Trade.Header", "Regional trade")}</div>

            <div style={s.caption}>
                <span>{t("CS2MP.UI.Trade.YourCity", "Your city now")}</span>
                <span>
                    ← {t("CS2MP.UI.Trade.In", "in")} | {t("CS2MP.UI.Trade.Out", "out")} →
                </span>
            </div>
            {utilities.map((flow, r) => (
                <FlowRow key={r} index={r} out={flow.out} inn={flow.in} scale={scale} label={capital(names[r])}
                    icon={RESOURCE[r].icon} color={RESOURCE[r].color} />
            ))}

            <div style={s.caption}>
                <span>{t("CS2MP.UI.Trade.Goods", "Goods (units per day)")}</span>
            </div>
            {goods.length === 0
                ? <div style={s.footer}>{t("CS2MP.UI.Trade.NoGoods", "No goods cross the map edge right now.")}</div>
                : goods.map(g => (
                    <FlowRow key={g.r} index={g.r} out={g.flow.out} inn={g.flow.in} scale={goodsScale}
                        label={names[g.r]} icon={goodsIcon(state.resources?.[g.r] ?? "")} color={GOODS_COLOR} />
                ))}

            <div style={s.caption}>
                <span>
                    {state.period > 0
                        ? format(t("CS2MP.UI.Trade.LastPeriod", "Last settlement (period {0})"), state.period)
                        : t("CS2MP.UI.Trade.NoPeriod", "No settlement yet")}
                </span>
                <span>
                    {state.isHost && state.nextSettle >= 0
                        ? format(t("CS2MP.UI.Trade.NextSettle", "Next settlement in {0} s"), state.nextSettle)
                        : t("CS2MP.UI.Trade.WaitingHost", "Settled by the host every 30 s")}
                </span>
            </div>
            {state.cities.map((city, i) => (
                <div key={i} style={{ ...s.cityRow, color: city.local ? "#4ac0f0" : "#ffffff" }}>
                    <div style={s.cityName}>{city.name}</div>
                    <div style={s.cityTrades}>{describeCity(city, names, t)}</div>
                    <div style={{
                        ...s.cityMoney,
                        color: city.money > 0 ? "#8fe08f" : city.money < 0 ? "#ff8a7a" : "rgba(255,255,255,0.6)",
                    }}>
                        {money(city.money)}
                    </div>
                </div>
            ))}

            <div style={{ ...s.cityRow, justifyContent: "space-between" }}>
                <span>{format(t("CS2MP.UI.Trade.SessionTotal", "Earned this session: {0}"), "")}</span>
                <span style={{
                    fontWeight: "bold",
                    color: state.sessionMoney > 0 ? "#8fe08f" : state.sessionMoney < 0 ? "#ff8a7a" : "#ffffff",
                }}>
                    {money(state.sessionMoney)}
                </span>
            </div>
            <div style={s.footer}>
                {t("CS2MP.UI.Trade.Explain",
                    "Sold/bought shows what was traded between players instead of with the outside world.")}
            </div>
        </div>
    );
};
