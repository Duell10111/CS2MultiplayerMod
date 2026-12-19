import { bindValue, trigger, useValue } from "cs2/api";
import { Button, Tooltip } from "cs2/ui";
import { CSSProperties, useMemo } from "react";
import { GROUP, parseArray, useT } from "mods/ui-helpers";
import { parseState, resourceColor, resourceName, TradeState, tradeState$ } from "mods/trade-panel";

// MultiplayerService.TradeCitiesJson: every player's city card, own city first; empty outside a trade region.
export const tradeCities$ = bindValue<string>(GROUP, "tradeCities", "");
// MultiplayerService.TradeVisitJson: the running visit (or the last visit error); empty when there is none.
export const tradeVisit$ = bindValue<string>(GROUP, "tradeVisit", "");
const tradeAllowVisits$ = bindValue<boolean>(GROUP, "tradeAllowVisits", true);
const tradeShowTicker$ = bindValue<boolean>(GROUP, "tradeShowTicker", true);

interface CityCard {
    id: number;
    player: string;
    city: string;
    local: boolean;
    inCity: boolean;
    population: number;
    money: number;
    milestone: number;
    happiness: number;
    acceptsVisits: boolean;
    // The city this player is visiting right now; empty for none.
    visiting: string;
    // coui:// URL of the latest picture; empty until one arrived.
    preview: string;
}

export interface VisitState {
    state: "none" | "requesting" | "downloading" | "savingown" | "loadingvisit" | "visiting" | "returning";
    player: string;
    city: string;
    percent: number;
    error: string;
}

export const parseVisit = (json: string): VisitState | null => {
    if (!json) return null;
    try {
        const v = JSON.parse(json);
        return v && typeof v.state === "string" ? v as VisitState : null;
    } catch {
        return null;
    }
};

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
    card: {
        display: "flex",
        alignItems: "flex-start",
        padding: "7rem 0",
        borderTop: "1rem solid rgba(157, 193, 222, 0.14)",
    },
    picture: {
        width: "128rem",
        height: "72rem",
        flexShrink: 0,
        marginRight: "10rem",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.35)",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        overflow: "hidden",
    },
    pictureImage: { width: "128rem", height: "72rem" },
    pictureEmpty: { width: "28rem", height: "28rem", opacity: 0.35 },
    body: { flex: 1, minWidth: 0, display: "flex", flexDirection: "column" },
    title: {
        fontSize: "14rem",
        fontWeight: "bold",
        color: "#ffffff",
        overflow: "hidden",
        textOverflow: "ellipsis",
        whiteSpace: "nowrap",
    },
    player: { fontSize: "11.5rem", color: "rgba(157, 193, 222, 0.9)", marginBottom: "4rem" },
    figures: { fontSize: "12rem", color: "rgba(255, 255, 255, 0.85)", lineHeight: "1.4" },
    note: { fontSize: "11.5rem", color: "rgba(255, 255, 255, 0.55)", marginTop: "3rem" },
    actions: { display: "flex", flexDirection: "column", alignItems: "flex-end", marginLeft: "8rem", flexShrink: 0 },
    button: {
        padding: "5rem 12rem",
        fontSize: "12.5rem",
        textTransform: "none",
        minWidth: "90rem",
    },
    settings: {
        display: "flex",
        alignItems: "center",
        justifyContent: "space-between",
        marginBottom: "6rem",
    },
    toggle: { display: "flex", alignItems: "center", fontSize: "12rem", color: "#ffffff", cursor: "pointer" },
    checkbox: {
        width: "16rem",
        height: "16rem",
        marginRight: "7rem",
        border: "1rem solid rgba(157, 193, 222, 0.6)",
        borderRadius: "2rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
    },
    check: { width: "12rem", height: "12rem" },
    empty: { fontSize: "11.5rem", color: "rgba(255, 255, 255, 0.55)", padding: "4rem 0" },
    trade: { fontSize: "12rem", marginTop: "3rem", lineHeight: "1.35" },
    toggles: { display: "flex", flexDirection: "column" },
};

const SmallButton = ({ label, hint, disabled, onSelect }: {
    label: string; hint?: string; disabled?: boolean; onSelect: () => void;
}) => {
    const button = (
        <Button variant="flat" disabled={disabled} onSelect={onSelect}
            style={{ ...s.button, opacity: disabled ? 0.45 : 1 }}>
            {label}
        </Button>
    );
    return hint ? <Tooltip tooltip={hint} direction="down">{button}</Tooltip> : button;
};

const Toggle = ({ on, label, onToggle }: { on: boolean; label: string; onToggle: () => void }) => (
    <div style={s.toggle} onClick={onToggle}>
        <div style={s.checkbox}>
            {on ? <img src="Media/Glyphs/Checkmark.svg" style={s.check} /> : null}
        </div>
        {label}
    </div>
);

/** What this city and another one traded in the last settlement: resources each way, largest first. */
const tradeWith = (state: TradeState | null, local: number, other: number) => {
    const sent: { r: number; value: number }[] = [];
    const got: { r: number; value: number }[] = [];
    for (const link of state?.links ?? []) {
        if (!(link.amount > 0)) continue;
        if (link.from === local && link.to === other) sent.push(link);
        else if (link.from === other && link.to === local) got.push(link);
    }
    const order = (a: { r: number; value: number }, b: { r: number; value: number }) => b.value - a.value || a.r - b.r;
    return { sent: sent.sort(order).map(l => l.r), got: got.sort(order).map(l => l.r) };
};

const MAX_TRADE_NAMES = 3;

const TradeLine = ({ state, local, other, t }: {
    state: TradeState | null; local: number; other: number; t: (k: string, f: string) => string;
}) => {
    if (!state) return null;
    const { sent, got } = tradeWith(state, local, other);
    if (sent.length === 0 && got.length === 0) return null;
    const names = (list: number[]) => list.slice(0, MAX_TRADE_NAMES).map(r => resourceName(state, r, t)).join(", ") +
        (list.length > MAX_TRADE_NAMES ? " +" + (list.length - MAX_TRADE_NAMES) : "");
    return (
        <div style={s.trade}>
            {sent.length > 0
                ? <span style={{ color: resourceColor(sent[0]) }}>
                    {"↑ " + format(t("CS2MP.UI.Cities.TradeSent", "you supply {0}"), names(sent))}
                </span>
                : null}
            {sent.length > 0 && got.length > 0 ? <span>{"  "}</span> : null}
            {got.length > 0
                ? <span style={{ color: resourceColor(got[0]) }}>
                    {"↓ " + format(t("CS2MP.UI.Cities.TradeGot", "you get {0}"), names(got))}
                </span>
                : null}
        </div>
    );
};

/** Why the visit button is off for this card, or null when a visit can start. */
const visitBlocker = (card: CityCard, visit: VisitState | null, t: (k: string, f: string) => string) => {
    if (visit && visit.state !== "none")
        return t("CS2MP.UI.Visit.BusyHint", "A visit is already running.");
    if (!card.inCity) return t("CS2MP.UI.Visit.NoCityHint", "This player has no city open right now.");
    if (!card.acceptsVisits) return t("CS2MP.UI.Visit.ClosedHint", "This player does not allow visits.");
    return null;
};

/** The trade view's city cards: a picture and the key figures of every city in the region, with a visit button. */
export const CityCards = () => {
    const t = useT();
    const json = useValue(tradeCities$);
    const visit = parseVisit(useValue(tradeVisit$));
    const allowVisits = useValue(tradeAllowVisits$);
    const showTicker = useValue(tradeShowTicker$);
    const stateJson = useValue(tradeState$);
    const state = useMemo(() => parseState(stateJson), [stateJson]);
    const cards = useMemo(() => parseArray<CityCard>(json), [json]);
    const localId = cards.find(c => c.local)?.id;

    return (
        <div style={s.box}>
            <div style={s.legend}>{t("CS2MP.UI.Cities.Header", "Cities of the region")}</div>
            <div style={s.settings}>
                <div style={s.toggles}>
                    <Toggle on={allowVisits} label={t("CS2MP.UI.Cities.AllowVisits", "Others may visit my city")}
                        onToggle={() => trigger(GROUP, "setTradeAllowVisits", !allowVisits)} />
                    <div style={{ height: "5rem" }} />
                    <Toggle on={showTicker} label={t("CS2MP.UI.Cities.ShowTicker", "Live ticker in game")}
                        onToggle={() => trigger(GROUP, "setTradeShowTicker", !showTicker)} />
                </div>
                <SmallButton
                    label={t("CS2MP.UI.Cities.Refresh", "New picture")}
                    hint={t("CS2MP.UI.Cities.RefreshHint",
                        "Takes a new picture of your city from the current camera view for the other players.")}
                    onSelect={() => trigger(GROUP, "refreshCityPreview")} />
            </div>
            {cards.length === 0
                ? <div style={s.empty}>{t("CS2MP.UI.Cities.None", "No city cards yet - they arrive within a few seconds.")}</div>
                : cards.map(card => {
                    const blocker = visitBlocker(card, visit, t);
                    return (
                        <div key={card.id} style={s.card}>
                            <div style={s.picture}>
                                {card.preview
                                    ? <img src={card.preview} style={s.pictureImage} />
                                    : <img src="Media/Glyphs/Residence.svg" style={s.pictureEmpty} />}
                            </div>
                            <div style={s.body}>
                                <div style={{ ...s.title, color: card.local ? "#4ac0f0" : "#ffffff" }}>
                                    {card.city || t("CS2MP.UI.Cities.Unnamed", "Unnamed city")}
                                </div>
                                <div style={s.player}>
                                    {card.local ? format(t("CS2MP.UI.Cities.You", "{0} (you)"), card.player) : card.player}
                                </div>
                                {card.inCity
                                    ? (
                                        <div style={s.figures}>
                                            {format(t("CS2MP.UI.Cities.Figures",
                                                "{0} citizens | {1} | milestone {2} | {3} % happy"),
                                                card.population.toLocaleString(), "¢" + card.money.toLocaleString(),
                                                card.milestone, card.happiness)}
                                        </div>
                                    )
                                    : <div style={s.note}>{t("CS2MP.UI.Cities.NoCity", "No city open right now.")}</div>}
                                {card.visiting
                                    ? <div style={s.note}>{format(t("CS2MP.UI.Cities.Visiting", "Visiting {0} right now."), card.visiting)}</div>
                                    : null}
                                {!card.local && localId !== undefined
                                    ? <TradeLine state={state} local={localId} other={card.id} t={t} />
                                    : null}
                            </div>
                            {!card.local ? (
                                <div style={s.actions}>
                                    <SmallButton
                                        label={t("CS2MP.UI.Visit.Button", "Visit")}
                                        disabled={blocker !== null}
                                        hint={blocker ?? t("CS2MP.UI.Visit.Hint",
                                            "Look around in a copy of this city. Your city is saved first and loaded " +
                                            "again when you return; nothing you do in the copy is kept.")}
                                        onSelect={() => trigger(GROUP, "visitCity", card.id)} />
                                </div>
                            ) : null}
                        </div>
                    );
                })}
        </div>
    );
};
