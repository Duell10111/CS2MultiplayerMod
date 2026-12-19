import { bindValue, useValue } from "cs2/api";
import { Portal } from "cs2/ui";
import { CSSProperties, useMemo } from "react";
import { GROUP, parseArray } from "mods/ui-helpers";

// MultiplayerService.RegionTickerJson: the current ticker lines, oldest first; empty when there are none.
const regionTicker$ = bindValue<string>(GROUP, "regionTicker", "");

interface TickerLine {
    id: number;
    kind: "build" | "fire" | "milestone" | "population" | "city" | "visit" | "trade";
    text: string;
}

const KIND_COLOR: Record<string, string> = {
    build: "#f5d34a",
    fire: "#ff6a4d",
    milestone: "#c69cf5",
    population: "#4ac0f0",
    city: "#9dc1de",
    visit: "#9dc1de",
    trade: "#8fe08f",
};

const s: Record<string, CSSProperties> = {
    stack: {
        position: "absolute",
        top: "70rem",
        right: "12rem",
        width: "360rem",
        display: "flex",
        flexDirection: "column",
        alignItems: "flex-end",
        pointerEvents: "none",
    },
    line: {
        display: "flex",
        alignItems: "stretch",
        marginBottom: "5rem",
        maxWidth: "360rem",
        backgroundColor: "rgba(24, 37, 50, 0.88)",
        borderRadius: "3rem",
        overflow: "hidden",
    },
    bar: { width: "4rem", flexShrink: 0 },
    text: { padding: "6rem 10rem", fontSize: "12.5rem", lineHeight: "1.35", color: "#ffffff" },
};

/**
 * In-game live ticker of a trade region: what happens in the other cities and with whom this city traded,
 * each line for a few seconds (MultiplayerService drops them).
 */
export const RegionTicker = () => {
    const json = useValue(regionTicker$);
    const lines = useMemo(() => parseArray<TickerLine>(json), [json]);
    if (lines.length === 0) return null;
    return (
        <Portal>
            <div style={s.stack}>
                {lines.map(line => (
                    <div key={line.id} style={s.line}>
                        <div style={{ ...s.bar, backgroundColor: KIND_COLOR[line.kind] ?? "#9dc1de" }} />
                        <div style={s.text}>{line.text}</div>
                    </div>
                ))}
            </div>
        </Portal>
    );
};
