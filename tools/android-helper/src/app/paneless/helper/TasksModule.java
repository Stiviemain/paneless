package app.paneless.helper;

import android.content.ComponentName;
import android.content.Context;
import android.content.pm.PackageManager;
import android.os.IBinder;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;
import java.util.List;
import java.util.concurrent.TimeUnit;

/**
 * Lists running tasks across main and virtual displays, hands off live tasks between displays
 * (moveRootTaskToDisplay), and launches apps/deep-link URIs onto specific virtual displays.
 */
public final class TasksModule {
    private final Context context;
    private final AppsModule apps;
    private Object atm;
    private Object am;

    public TasksModule(DaemonServer server, AppsModule apps) {
        this.context = server.context();
        this.apps = apps;
    }

    public void register(DaemonServer server) {
        server.handle("tasks_list", (req, bin) -> handleList(req));
        server.handle("task_move", (req, bin) -> handleMove(req));
        server.handle("launch_intent", (req, bin) -> handleLaunch(req));
        server.handle("display_fullscreen", (req, bin) -> handleDisplayFullscreen(req));
    }

    private Object activityTaskManager() {
        if (atm != null) return atm;
        try {
            Class<?> sm = Class.forName("android.os.ServiceManager");
            IBinder b = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, "activity_task");
            if (b == null) return null;
            Class<?> stub = Class.forName("android.app.IActivityTaskManager$Stub");
            atm = stub.getDeclaredMethod("asInterface", IBinder.class).invoke(null, b);
        } catch (Throwable ignored) { }
        return atm;
    }

    private Object activityManager() {
        if (am != null) return am;
        try {
            Class<?> sm = Class.forName("android.os.ServiceManager");
            IBinder b = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, "activity");
            if (b == null) return null;
            Class<?> stub = Class.forName("android.app.IActivityManager$Stub");
            am = stub.getDeclaredMethod("asInterface", IBinder.class).invoke(null, b);
        } catch (Throwable ignored) { }
        return am;
    }

    private DaemonServer.Result handleList(JSONObject req) throws Exception {
        int maxNum = Math.max(1, Math.min(50, req.optInt("maxNum", 25)));
        PackageManager pm = context.getPackageManager();
        JSONArray arr = new JSONArray();

        Object svc = activityTaskManager();
        List<?> infos = null;
        if (svc != null) {
            try {
                Method m = svc.getClass().getMethod("getAllRootTaskInfos");
                infos = (List<?>) m.invoke(svc);
            } catch (Throwable ignored) { }
            if (infos == null) {
                try {
                    Method m = svc.getClass().getMethod("getTasks", int.class);
                    infos = (List<?>) m.invoke(svc, maxNum);
                } catch (Throwable ignored) { }
            }
        }
        if (infos == null && activityManager() != null) {
            try {
                Method m = activityManager().getClass().getMethod("getTasks", int.class);
                infos = (List<?>) m.invoke(activityManager(), maxNum);
            } catch (Throwable ignored) { }
        }

        if (infos != null) {
            for (Object info : infos) {
                if (info == null || arr.length() >= maxNum) continue;
                int taskId = readInt(info, "taskId", readInt(info, "id", -1));
                if (taskId < 0) continue;
                int displayId = readInt(info, "displayId", 0);
                boolean visible = readBool(info, "visible", readBool(info, "isVisible", false));
                ComponentName top = readComponent(info, "topActivity");
                if (top == null) top = readComponent(info, "baseActivity");
                String pkg = top != null ? top.getPackageName() : "";
                String act = top != null ? top.getClassName() : "";
                if (pkg.isEmpty()) continue;

                String label = pkg;
                try {
                    label = AppsModule.clean(pm.getApplicationLabel(pm.getApplicationInfo(pkg, 0)));
                } catch (Throwable ignored) { }

                JSONObject o = new JSONObject();
                o.put("taskId", taskId);
                o.put("displayId", displayId);
                o.put("package", pkg);
                o.put("activity", act);
                o.put("label", label);
                o.put("visible", visible);
                arr.put(o);
            }
        }

        JSONObject res = new JSONObject();
        res.put("tasks", arr);
        return DaemonServer.Result.ok(res);
    }

    private DaemonServer.Result handleMove(JSONObject req) throws Exception {
        int taskId = req.optInt("taskId", -1);
        int displayId = req.optInt("displayId", 0);
        if (taskId < 0) return DaemonServer.Result.fail("Missing taskId.");

        Object svc = activityTaskManager();
        if (svc != null) {
            for (String name : new String[]{"moveRootTaskToDisplay", "moveStackToDisplay"}) {
                try {
                    Method m = svc.getClass().getMethod(name, int.class, int.class);
                    m.invoke(svc, taskId, displayId);
                    JSONObject res = new JSONObject();
                    res.put("taskId", taskId);
                    res.put("displayId", displayId);
                    return DaemonServer.Result.ok(res);
                } catch (NoSuchMethodException ignored) { }
            }
        }

        // Shell fallback works across OEMs when Binder method signature varies.
        AmResult r = runAm(java.util.Arrays.asList(
                "am", "display", "move-stack", String.valueOf(taskId), String.valueOf(displayId)), 8);
        if (r.exitCode != 0) return DaemonServer.Result.fail("Could not move task " + taskId + " to display " + displayId);
        JSONObject res = new JSONObject();
        res.put("taskId", taskId);
        res.put("displayId", displayId);
        return DaemonServer.Result.ok(res);
    }

    private static boolean isValidPackageName(String pkg) {
        if (pkg.isEmpty() || pkg.startsWith("-")) return false;
        for (int i = 0; i < pkg.length(); i++) {
            char c = pkg.charAt(i);
            boolean ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    private static boolean isSafeLaunchUri(String uri) {
        if (uri.isEmpty() || uri.startsWith("-")) return false;
        for (int i = 0; i < uri.length(); i++) {
            if (uri.charAt(i) < 0x20) return false;
        }
        int colon = uri.indexOf(':');
        if (colon <= 0) return false;
        String scheme = uri.substring(0, colon).toLowerCase(java.util.Locale.ROOT);
        if (!Character.isLetter(scheme.charAt(0))) return false;
        for (int i = 1; i < scheme.length(); i++) {
            char c = scheme.charAt(i);
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '.' || c == '-')) return false;
        }
        return !("file".equals(scheme) || "content".equals(scheme) || "intent".equals(scheme) || "javascript".equals(scheme));
    }

    @SuppressWarnings("unchecked")
    private DaemonServer.Result handleLaunch(JSONObject req) throws Exception {
        String pkg = req.optString("package", "").trim();
        String uri = req.optString("uri", "").trim();
        String action = req.optString("action", "").trim();
        int displayId = req.optInt("displayId", 0);
        int userId = Math.max(0, req.optInt("userId", 0));

        if (pkg.isEmpty() && uri.isEmpty()) {
            return DaemonServer.Result.fail("Specify package or uri.");
        }
        if (!pkg.isEmpty() && !isValidPackageName(pkg)) {
            return DaemonServer.Result.fail("Invalid package name.");
        }
        if (!action.isEmpty() && !"android.intent.action.VIEW".equals(action)) {
            return DaemonServer.Result.fail("Unsupported intent action.");
        }
        if (!uri.isEmpty() && !isSafeLaunchUri(uri)) {
            return DaemonServer.Result.fail("Blocked or invalid URI scheme.");
        }

        java.util.ArrayList<String> cmd = new java.util.ArrayList<>();
        cmd.add("am");
        cmd.add("start");
        if (userId > 0) {
            cmd.add("--user");
            cmd.add(String.valueOf(userId));
        }
        if (displayId > 0) {
            cmd.add("--display");
            cmd.add(String.valueOf(displayId));
        }
        if (!uri.isEmpty()) {
            cmd.add("-a");
            cmd.add(action.isEmpty() ? "android.intent.action.VIEW" : action);
            cmd.add("-d");
            cmd.add(uri);
            if (!pkg.isEmpty()) {
                cmd.add("-p");
                cmd.add(pkg);
            }
        } else if (userId > 0 && apps != null) {
            String err = apps.launchAppForUser(pkg, userId, displayId);
            if (err != null) return DaemonServer.Result.fail(err);
            JSONObject res = new JSONObject();
            res.put("output", "OK");
            res.put("displayId", displayId);
            return DaemonServer.Result.ok(res);
        } else {
            // Resolve launcher component for clean display-targeted start.
            ComponentName resolved = null;
            if (userId > 0) {
                try {
                    android.content.Intent probe = new android.content.Intent(android.content.Intent.ACTION_MAIN)
                            .addCategory(android.content.Intent.CATEGORY_LAUNCHER).setPackage(pkg);
                    PackageManager pm = context.getPackageManager();
                    Method m = pm.getClass().getMethod("queryIntentActivitiesAsUser", android.content.Intent.class, int.class, int.class);
                    List<android.content.pm.ResolveInfo> ris = (List<android.content.pm.ResolveInfo>) m.invoke(pm, probe, 0x00000200, userId);
                    if (ris != null && !ris.isEmpty() && ris.get(0).activityInfo != null) {
                        resolved = new ComponentName(ris.get(0).activityInfo.packageName, ris.get(0).activityInfo.name);
                    }
                } catch (Throwable ignored) { }
            } else {
                android.content.Intent launch = context.getPackageManager().getLaunchIntentForPackage(pkg);
                if (launch != null) resolved = launch.getComponent();
            }
            if (resolved != null) {
                cmd.add("-n");
                cmd.add(resolved.flattenToShortString());
            } else {
                cmd.add("-a");
                cmd.add("android.intent.action.MAIN");
                cmd.add("-c");
                cmd.add("android.intent.category.LAUNCHER");
                cmd.add("-p");
                cmd.add(pkg);
            }
        }

        AmResult r = runAm(cmd, 8);
        String text = r.output.trim();
        if (r.exitCode != 0 || text.contains("Error:")) {
            return DaemonServer.Result.fail(text.isEmpty() ? "Launch failed" : text);
        }
        JSONObject res = new JSONObject();
        res.put("output", text);
        res.put("displayId", displayId);
        return DaemonServer.Result.ok(res);
    }

    /**
     * Forces a virtual display (and its top app task) to fill the full display bounds even on tablets
     * with force_desktop_mode_on_external_displays=1 (e.g. Xiaomi HyperOS / Samsung DeX), which otherwise
     * open Remote apps as tiny centered FREEFORM floating windows.
     */
    private DaemonServer.Result handleDisplayFullscreen(JSONObject req) throws Exception {
        int displayId = req.optInt("displayId", -1);
        String pkg = req.optString("package", "").trim();
        if (displayId <= 0) return DaemonServer.Result.fail("displayId must be > 0.");

        int w = req.optInt("width", 0);
        int h = req.optInt("height", 0);
        try {
            android.hardware.display.DisplayManager dm =
                    (android.hardware.display.DisplayManager) context.getSystemService(Context.DISPLAY_SERVICE);
            android.view.Display d = dm != null ? dm.getDisplay(displayId) : null;
            if (d != null) {
                android.graphics.Point sz = new android.graphics.Point();
                d.getRealSize(sz);
                if (sz.x > 0 && sz.y > 0) { w = sz.x; h = sz.y; }
            }
        } catch (Throwable ignored) { }

        // 1. Switch the virtual display's windowing mode directly to WINDOWING_MODE_FULLSCREEN (1).
        //    Standard AOSP `wm set-display-windowing-mode -d <id> 1` works across Pixel, Xiaomi HyperOS,
        //    and Samsung tablets (where force_desktop_mode_on_external_displays=1 defaults new displays to FREEFORM).
        boolean setDisplayMode = false;
        try {
            Process p = new ProcessBuilder("wm", "set-display-windowing-mode", "-d", String.valueOf(displayId), "1")
                    .redirectErrorStream(true).start();
            p.getInputStream().readAllBytes();
            setDisplayMode = p.waitFor() == 0;
        } catch (Throwable ignored) { }

        if (!setDisplayMode) {
            try {
                Class<?> sm = Class.forName("android.os.ServiceManager");
                IBinder wb = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, "window");
                if (wb != null) {
                    Object wm = Class.forName("android.view.IWindowManager$Stub")
                            .getDeclaredMethod("asInterface", IBinder.class).invoke(null, wb);
                    if (wm != null) {
                        try {
                            wm.getClass().getMethod("setWindowingMode", int.class, int.class).invoke(wm, displayId, 1);
                            setDisplayMode = true;
                        } catch (Throwable ignored) { }
                    }
                }
            } catch (Throwable ignored) { }
        }

        // 2. Find the app's task on this display and force fullscreen / full bounds if needed.
        int targetTaskId = -1;
        Object svc = activityTaskManager();
        if (svc != null) {
            List<?> infos = null;
            try { infos = (List<?>) svc.getClass().getMethod("getAllRootTaskInfos").invoke(svc); } catch (Throwable ignored) { }
            if (infos == null || infos.isEmpty()) {
                try { infos = (List<?>) svc.getClass().getMethod("getTasks", int.class).invoke(svc, 30); } catch (Throwable ignored) { }
            }
            if (infos != null) {
                for (Object info : infos) {
                    if (info == null) continue;
                    int dId = readInt(info, "displayId", -1);
                    if (dId != displayId) continue;
                    ComponentName top = readComponent(info, "topActivity");
                    if (top == null) top = readComponent(info, "baseActivity");
                    String p = top != null ? top.getPackageName() : "";
                    if (!pkg.isEmpty() && !pkg.equals(p)) continue;
                    int tid = readInt(info, "taskId", readInt(info, "id", -1));
                    if (tid > 0) { targetTaskId = tid; break; }
                }
            }
        }

        boolean resized = false;
        if (targetTaskId > 0 && !setDisplayMode) {
            if (svc != null) {
                try {
                    svc.getClass().getMethod("setTaskWindowingMode", int.class, int.class, boolean.class)
                            .invoke(svc, targetTaskId, 1, true);
                } catch (Throwable ignored) { }
            }
            if (w > 0 && h > 0) {
                try {
                    Process p = new ProcessBuilder("am", "task", "resize", String.valueOf(targetTaskId), "0", "0", String.valueOf(w), String.valueOf(h))
                            .redirectErrorStream(true).start();
                    p.getInputStream().readAllBytes();
                    resized = p.waitFor() == 0;
                } catch (Throwable ignored) { }
            }
        }

        JSONObject res = new JSONObject();
        res.put("displayId", displayId);
        res.put("taskId", targetTaskId);
        res.put("width", w);
        res.put("height", h);
        res.put("setDisplayMode", setDisplayMode);
        res.put("resized", resized);
        return DaemonServer.Result.ok(res);
    }

    private static int readInt(Object o, String field, int fallback) {
        try {
            Field f = findField(o.getClass(), field);
            return f != null ? f.getInt(o) : fallback;
        } catch (Throwable ignored) { return fallback; }
    }

    private static boolean readBool(Object o, String field, boolean fallback) {
        try {
            Field f = findField(o.getClass(), field);
            return f != null ? f.getBoolean(o) : fallback;
        } catch (Throwable ignored) { return fallback; }
    }

    private static ComponentName readComponent(Object o, String field) {
        try {
            Field f = findField(o.getClass(), field);
            Object v = f != null ? f.get(o) : null;
            return v instanceof ComponentName ? (ComponentName) v : null;
        } catch (Throwable ignored) { return null; }
    }

    private static Field findField(Class<?> cls, String name) {
        for (Class<?> c = cls; c != null; c = c.getSuperclass()) {
            try {
                Field f = c.getDeclaredField(name);
                f.setAccessible(true);
                return f;
            } catch (NoSuchFieldException ignored) { }
        }
        return null;
    }

    private static final int MAX_AM_OUTPUT_BYTES = 64 * 1024;

    private static final class AmResult {
        final int exitCode;
        final String output;

        AmResult(int exitCode, String output) {
            this.exitCode = exitCode;
            this.output = output;
        }
    }

    private static AmResult runAm(List<String> cmd, int timeoutSec) throws Exception {
        Process p = new ProcessBuilder(cmd).redirectErrorStream(true).start();
        try {
            ByteArrayOutputStream buf = new ByteArrayOutputStream();
            byte[] chunk = new byte[4096];
            try (InputStream in = p.getInputStream()) {
                int n;
                while ((n = in.read(chunk)) >= 0) {
                    if (buf.size() < MAX_AM_OUTPUT_BYTES) {
                        int take = Math.min(n, MAX_AM_OUTPUT_BYTES - buf.size());
                        buf.write(chunk, 0, take);
                    }
                }
            }
            if (!p.waitFor(timeoutSec, TimeUnit.SECONDS)) {
                p.destroyForcibly();
                throw new Exception("Command timed out");
            }
            return new AmResult(p.exitValue(), buf.toString(StandardCharsets.UTF_8.name()));
        } finally {
            if (p.isAlive()) p.destroyForcibly();
        }
    }
}
