import { trigger, useValue } from "cs2/api";
import { Button, Portal } from "cs2/ui";
import { CSSProperties } from "react";
import { GROUP, useT } from "mods/ui-helpers";
import { parseVisit, tradeVisit$ } from "mods/trade-cities";

const format = (text: string, ...args: (string | number)[]) =>
    args.reduce<string>((acc, arg, i) => acc.split("{" + i + "}").join(String(arg)), text);

const s: Record<string, CSSProperties> = {
    banner: {
        position: "absolute",
        top: "60rem",
        left: "50%",
        transform: "translateX(-50%)",
        maxWidth: "720rem",
        display: "flex",
        alignItems: "center",
        padding: "8rem 10rem 8rem 16rem",
        backgroundColor: "rgba(24, 37, 50, 0.92)",
        border: "1rem solid rgba(74, 192, 240, 0.55)",
        borderRadius: "4rem",
        color: "#ffffff",
        fontSize: "14rem",
        pointerEvents: "auto",
    },
    text: { display: "flex", flexDirection: "column", marginRight: "14rem" },
    error: { color: "#ff8a7a", fontSize: "12.5rem", marginTop: "3rem" },
    button: { padding: "6rem 14rem", fontSize: "13rem", textTransform: "none", marginLeft: "6rem" },
};

/**
 * In-game banner for a trade-region city visit: progress while the copy arrives and loads, the way back
 * while looking around, and why a visit failed.
 */
export const VisitBanner = () => {
    const t = useT();
    const visit = parseVisit(useValue(tradeVisit$));
    if (!visit) return null;

    const where = visit.city
        ? (visit.player ? visit.city + " (" + visit.player + ")" : visit.city)
        : visit.player || "?";
    let line = "";
    let action: { label: string; event: string } | null = null;
    switch (visit.state) {
        case "requesting":
            line = format(t("CS2MP.UI.Visit.Requesting", "Asking {0} for a visit..."), where);
            action = { label: t("CS2MP.UI.Cancel", "Cancel"), event: "cancelVisit" };
            break;
        case "downloading":
            line = visit.percent >= 0
                ? format(t("CS2MP.UI.Visit.Downloading", "Receiving {0}: {1} %"), where, visit.percent)
                : format(t("CS2MP.UI.Visit.Preparing", "{0} is saving a copy of the city..."), where);
            action = { label: t("CS2MP.UI.Cancel", "Cancel"), event: "cancelVisit" };
            break;
        case "savingown":
            line = t("CS2MP.UI.Visit.SavingOwn", "Saving your city for the way back...");
            break;
        case "loadingvisit":
            line = format(t("CS2MP.UI.Visit.Loading", "Loading {0}..."), where);
            break;
        case "visiting":
            line = format(t("CS2MP.UI.Visit.Visiting",
                "You are visiting {0}. Look around - nothing you do here is saved."), where);
            action = { label: t("CS2MP.UI.Visit.Return", "Back to my city"), event: "returnFromVisit" };
            break;
        case "returning":
            line = t("CS2MP.UI.Visit.Returning", "Loading your city...");
            break;
        default:
            action = { label: t("CS2MP.UI.Visit.Dismiss", "OK"), event: "dismissVisitError" };
            break;
    }

    return (
        <Portal>
            <div style={s.banner}>
                <div style={s.text}>
                    {line ? <div>{line}</div> : null}
                    {visit.error ? <div style={line ? s.error : { ...s.error, marginTop: "0" }}>{visit.error}</div> : null}
                </div>
                {action
                    ? <Button variant="flat" style={s.button} onSelect={() => trigger(GROUP, action!.event)}>{action.label}</Button>
                    : null}
            </div>
        </Portal>
    );
};
