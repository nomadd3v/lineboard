import { dotnet } from './_framework/dotnet.js'

const is_browser = typeof window != "undefined";
if (!is_browser) throw new Error(`Expected to be running in a browser`);

const dotnetRuntime = await dotnet
    .withDiagnosticTracing(false)
    .withApplicationArgumentsFromQuery()
    .create();

// BOARD PIN: the board reloads into the PIN screen when its session ends, and asks /board/session
// whether a refused socket means "signed out" (401) or just "the KDS is unreachable".
dotnetRuntime.setModuleImports('main.js', {
    reloadPage: () => globalThis.location.reload(),
    boardSession: async () => {
        try {
            const r = await fetch('./session', { cache: 'no-store', credentials: 'same-origin' });
            return r.status === 401 ? 0 : (r.ok ? 1 : -1);
        } catch { return -1; }
    },
});

const config = dotnetRuntime.getConfig();

// The page URL is the board's only configuration: the relay socket is /board/ws on the same
// origin, and ?zoom= sets this screen's board zoom.
await dotnetRuntime.runMain(config.mainAssemblyName, [globalThis.location.href]);
