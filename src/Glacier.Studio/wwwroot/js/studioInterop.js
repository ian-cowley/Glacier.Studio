window.glacierStudio = (() => {
    let shortcutHandler = null;

    function setZoom(percent) {
        const clamped = Math.max(75, Math.min(175, Number(percent) || 100));
        document.documentElement.style.zoom = "";
        document.documentElement.style.setProperty("--gs-zoom", (clamped / 100).toString());
    }

    const ALLOWED_ACCENT_VARS = new Set([
        "--accent-primary",
        "--accent-hover",
        "--accent-text",
        "--accent-subtle"
    ]);
    const SAFE_HEX_COLOR_RE = /^#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?$/;

    function applyAppearance(theme, fontSizePx, accentVars) {
        const root = document.documentElement;
        let resolved = theme || "dark";
        if (resolved === "system" && window.matchMedia) {
            resolved = window.matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark";
        }
        const resolvedTheme = resolved === "light" ? "light" : "dark";
        root.setAttribute("data-theme", resolvedTheme);
        const size = Math.max(11, Math.min(22, Number(fontSizePx) || 14));
        root.style.setProperty("--studio-font-size", `${size}px`);

        if (accentVars && typeof accentVars === "object") {
            const palette = accentVars[resolvedTheme] && typeof accentVars[resolvedTheme] === "object"
                ? accentVars[resolvedTheme]
                : accentVars;
            for (const varName of ALLOWED_ACCENT_VARS) {
                const value = palette[varName];
                if (typeof value === "string" && SAFE_HEX_COLOR_RE.test(value)) {
                    root.style.setProperty(varName, value);
                }
            }
        }
    }

    async function copyText(text) {
        if (!text) return false;
        try {
            if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
                await navigator.clipboard.writeText(text);
                return true;
            }
        } catch {
            // Fall through to execCommand fallback for WebView2 focus edge cases
        }

        try {
            const ta = document.createElement("textarea");
            ta.value = text;
            ta.setAttribute("readonly", "");
            ta.style.position = "fixed";
            ta.style.opacity = "0";
            ta.style.left = "-9999px";
            document.body.appendChild(ta);
            ta.select();
            const ok = document.execCommand("copy");
            document.body.removeChild(ta);
            return !!ok;
        } catch {
            return false;
        }
    }

    function scrollToHeading(lineNumber) {
        const el = document.getElementById(`heading-line-${lineNumber}`);
        if (el) {
            el.scrollIntoView({ behavior: "smooth", block: "start" });
        }
    }

    function scrollToBottom(elementId, smooth) {
        const el = document.getElementById(elementId);
        if (!el) return;
        el.scrollTo({
            top: el.scrollHeight,
            behavior: smooth ? "smooth" : "auto"
        });
    }

    function isScrolledNearBottom(elementId, thresholdPx) {
        const el = document.getElementById(elementId);
        if (!el) return true;
        const threshold = typeof thresholdPx === "number" ? thresholdPx : 80;
        return (el.scrollHeight - el.scrollTop - el.clientHeight) <= threshold;
    }

    function focusSelector(selector) {
        try {
            const el = document.querySelector(selector);
            if (el && typeof el.focus === "function") {
                el.focus();
                return true;
            }
        } catch { }
        return false;
    }

    function registerGlobalShortcuts(dotNetRef) {
        unregisterGlobalShortcuts();
        shortcutHandler = (e) => {
            if (!dotNetRef) return;
            const mod = e.ctrlKey || e.metaKey;
            const key = (e.key || "").toLowerCase();

            if (mod && key === "k") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "command-palette");
            } else if (mod && key === ",") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "settings");
            } else if (mod && key === "b") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "toggle-right-panel");
            } else if (mod && e.shiftKey && key === "h") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "toggle-compact-hud");
            } else if (mod && key === "n" && !e.shiftKey) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "new-thread");
            } else if (e.key === "Escape") {
                dotNetRef.invokeMethodAsync("OnGlobalShortcut", "escape");
            }
        };
        window.addEventListener("keydown", shortcutHandler, true);
    }

    function unregisterGlobalShortcuts() {
        if (shortcutHandler) {
            window.removeEventListener("keydown", shortcutHandler, true);
            shortcutHandler = null;
        }
    }

    function downloadBase64File(filename, mimeType, base64) {
        if (!base64 || !filename) return false;
        const allowedMimes = new Set([
            "image/png", "image/jpeg", "image/webp", "image/gif",
            "video/mp4", "video/webm",
            "audio/wav", "audio/x-wav", "audio/mpeg", "audio/ogg"
        ]);
        const safeMime = allowedMimes.has((mimeType || "").toLowerCase()) ? mimeType : "application/octet-stream";
        const safeName = filename.replace(/[^a-zA-Z0-9._-]/g, "_");
        try {
            const binary = atob(base64);
            const bytes = new Uint8Array(binary.length);
            for (let i = 0; i < binary.length; i++) {
                bytes[i] = binary.charCodeAt(i);
            }
            const blob = new Blob([bytes], { type: safeMime });
            const url = URL.createObjectURL(blob);
            const a = document.createElement("a");
            a.href = url;
            a.download = safeName;
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            return true;
        } catch {
            return false;
        }
    }

    return {
        setZoom,
        applyAppearance,
        copyText,
        downloadBase64File,
        scrollToHeading,
        scrollToBottom,
        isScrolledNearBottom,
        focusSelector,
        registerGlobalShortcuts,
        unregisterGlobalShortcuts
    };
})();
