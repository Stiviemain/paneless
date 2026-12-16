package app.paneless.helper;

import android.app.ActivityOptions;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.ApplicationInfo;
import android.content.pm.LauncherActivityInfo;
import android.content.pm.LauncherApps;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Rect;
import android.graphics.drawable.Drawable;
import android.os.Bundle;
import android.os.IBinder;
import android.os.UserHandle;
import android.os.UserManager;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Launcher app listing and adaptive icon rendering via PackageManager.
 * Shared by both the legacy CLI commands and the persistent daemon RPCs.
 */
public final class AppsModule {
    private static final int MATCH_DISABLED_COMPONENTS = 0x00000200;
    private static final int FLAG_MANAGED_PROFILE = 0x00000020;
    private static final int FLAG_PROFILE = 0x00001000;
    private static final Pattern USER_INFO_RX = Pattern.compile("UserInfo\\{(\\d+):([^:]*):([0-9a-fA-F]+)\\}");

    private final Context context;
    private final PackageManager pm;

    public AppsModule(Context context) {
        this.context = context;
        this.pm = context.getPackageManager();
    }

    public static final class ProfileInfo {
        public final int userId;
        public final String kind;
        public final String name;

        public ProfileInfo(int userId, String kind, String name) {
            this.userId = userId;
            this.kind = kind;
            this.name = name;
        }
    }

    public void register(DaemonServer server) {
        server.handle("apps", (req, bin) -> {
            JSONArray list = listLauncherAppsJson();
            JSONObject res = new JSONObject();
            res.put("apps", list);
            return DaemonServer.Result.ok(res);
        });

        server.handle("icons", (req, bin) -> {
            int size = Math.max(16, Math.min(512, req.optInt("size", 128)));
            int userId = Math.max(0, req.optInt("userId", 0));
            JSONArray pkgs = req.optJSONArray("packages");
            JSONArray items = new JSONArray();
            if (pkgs != null) {
                for (int i = 0; i < pkgs.length(); i++) {
                    String pkg = pkgs.optString(i, "");
                    if (pkg.isEmpty()) continue;
                    IconInfo info = loadIcon(pkg, size, userId);
                    if (info == null) continue;
                    JSONObject obj = new JSONObject();
                    obj.put("package", pkg);
                    obj.put("name", info.name);
                    obj.put("png", info.pngBase64);
                    items.put(obj);
                }
            }
            JSONObject res = new JSONObject();
            res.put("icons", items);
            return DaemonServer.Result.ok(res);
        });
    }

    public List<ProfileInfo> listProfiles() {
        Map<Integer, ProfileInfo> byId = new HashMap<>();
        byId.put(0, new ProfileInfo(0, "personal", ""));

        List<?> userInfos = null;
        try {
            UserManager um = (UserManager) context.getSystemService(Context.USER_SERVICE);
            if (um != null) {
                Method m = um.getClass().getMethod("getProfiles", int.class);
                userInfos = (List<?>) m.invoke(um, 0);
            }
        } catch (Throwable ignored) { }

        if (userInfos == null) {
            try {
                Class<?> sm = Class.forName("android.os.ServiceManager");
                IBinder b = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, Context.USER_SERVICE);
                if (b != null) {
                    Object ium = Class.forName("android.os.IUserManager$Stub")
                            .getDeclaredMethod("asInterface", IBinder.class).invoke(null, b);
                    if (ium != null) {
                        Method m = ium.getClass().getMethod("getProfiles", int.class, boolean.class);
                        userInfos = (List<?>) m.invoke(ium, 0, false);
                    }
                }
            } catch (Throwable ignored) { }
        }

        if (userInfos != null) {
            for (Object ui : userInfos) {
                if (ui == null) continue;
                int id = readIntField(ui, "id", -1);
                if (id <= 0 || byId.containsKey(id)) continue;
                String name = clean(readStringField(ui, "name", ""));
                int flags = readIntField(ui, "flags", 0);
                String userType = readStringField(ui, "userType", "");
                boolean managed = readBoolMethod(ui, "isManagedProfile") || (flags & FLAG_MANAGED_PROFILE) != 0
                        || userType.toUpperCase(Locale.ROOT).contains("MANAGED");
                boolean clone = readBoolMethod(ui, "isCloneProfile")
                        || userType.toUpperCase(Locale.ROOT).contains("CLONE")
                        || id == 95 || id == 999;
                boolean priv = readBoolMethod(ui, "isPrivateProfile")
                        || userType.toUpperCase(Locale.ROOT).contains("PRIVATE");
                boolean isProfile = managed || clone || priv || readBoolMethod(ui, "isProfile") || (flags & FLAG_PROFILE) != 0;
                if (!isProfile) continue;
                String kind = managed ? "work" : clone ? "clone" : priv ? "private" : "profile";
                byId.put(id, new ProfileInfo(id, kind, name));
            }
        }

        if (byId.size() == 1) {
            // Shell fallback via `pm list users` if UserManager.getProfiles is restricted.
            try {
                Process p = new ProcessBuilder("pm", "list", "users").redirectErrorStream(true).start();
                ByteArrayOutputStream buf = new ByteArrayOutputStream();
                byte[] chunk = new byte[2048];
                try (InputStream in = p.getInputStream()) {
                    int n;
                    while ((n = in.read(chunk)) >= 0) buf.write(chunk, 0, n);
                }
                if (p.waitFor(5, TimeUnit.SECONDS)) {
                    String out = buf.toString(StandardCharsets.UTF_8.name());
                    Matcher m = USER_INFO_RX.matcher(out);
                    while (m.find()) {
                        int id = Integer.parseInt(m.group(1));
                        if (id <= 0 || byId.containsKey(id)) continue;
                        String name = clean(m.group(2));
                        int flags = (int) Long.parseLong(m.group(3), 16);
                        boolean managed = (flags & FLAG_MANAGED_PROFILE) != 0;
                        boolean clone = id == 95 || id == 999;
                        if (!managed && (flags & FLAG_PROFILE) == 0 && !clone) continue;
                        String kind = managed ? "work" : clone ? "clone" : "profile";
                        byId.put(id, new ProfileInfo(id, kind, name));
                    }
                } else {
                    p.destroyForcibly();
                }
            } catch (Throwable ignored) { }
        }

        List<ProfileInfo> result = new ArrayList<>(byId.values());
        Collections.sort(result, Comparator.comparingInt(p -> p.userId));
        return result;
    }

    public static UserHandle userHandleOf(int userId) {
        try {
            Method m = UserHandle.class.getMethod("of", int.class);
            Object uh = m.invoke(null, userId);
            if (uh instanceof UserHandle) return (UserHandle) uh;
        } catch (Throwable ignored) { }
        try {
            Method m = UserHandle.class.getMethod("getUserHandleForUid", int.class);
            Object uh = m.invoke(null, userId * 100000);
            if (uh instanceof UserHandle) return (UserHandle) uh;
        } catch (Throwable ignored) { }
        return android.os.Process.myUserHandle();
    }

    private PackageManager packageManagerForUser(int userId) {
        if (userId <= 0) return pm;
        try {
            Method m = Context.class.getMethod("createContextAsUser", UserHandle.class, int.class);
            Context uctx = (Context) m.invoke(context, userHandleOf(userId), 0);
            if (uctx != null && uctx.getPackageManager() != null) return uctx.getPackageManager();
        } catch (Throwable ignored) { }
        return pm;
    }

    @SuppressWarnings("unchecked")
    public List<ResolveInfo> queryLauncherActivities(int userId) {
        Intent launcher = new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER);
        if (userId <= 0) {
            return pm.queryIntentActivities(launcher, 0);
        }

        List<ResolveInfo> found = null;
        try {
            Method m = pm.getClass().getMethod("queryIntentActivitiesAsUser", Intent.class, int.class, int.class);
            found = (List<ResolveInfo>) m.invoke(pm, launcher, MATCH_DISABLED_COMPONENTS, userId);
        } catch (Throwable ignored) { }

        if (found == null) {
            try {
                PackageManager upm = packageManagerForUser(userId);
                if (upm != pm) found = upm.queryIntentActivities(launcher, MATCH_DISABLED_COMPONENTS);
            } catch (Throwable ignored) { }
        }

        if (found != null) {
            List<ResolveInfo> filtered = new ArrayList<>(found.size());
            for (ResolveInfo ri : found) {
                if (ri == null || ri.activityInfo == null || ri.activityInfo.applicationInfo == null) continue;
                ApplicationInfo ai = ri.activityInfo.applicationInfo;
                // Keep enabled activities, plus user-installed/cloned apps frozen by Shelter (disabled-user).
                boolean keep = (ai.enabled && ri.activityInfo.isEnabled())
                        || ((ai.flags & ApplicationInfo.FLAG_SYSTEM) == 0 && ri.activityInfo.enabled);
                if (keep) filtered.add(ri);
            }
            return filtered;
        }

        return Collections.emptyList();
    }

    public JSONArray listLauncherAppsJson() throws Exception {
        JSONArray arr = new JSONArray();
        for (ProfileInfo p : listProfiles()) {
            Set<String> seen = new HashSet<>();
            if (p.userId > 0) {
                try {
                    LauncherApps la = (LauncherApps) context.getSystemService(Context.LAUNCHER_APPS_SERVICE);
                    if (la != null) {
                        List<LauncherActivityInfo> activities = la.getActivityList(null, userHandleOf(p.userId));
                        if (activities != null) {
                            for (LauncherActivityInfo lai : activities) {
                                ApplicationInfo ai = lai.getApplicationInfo();
                                String pkg = ai != null ? ai.packageName : lai.getComponentName().getPackageName();
                                if (!seen.add(pkg)) continue;
                                JSONObject obj = new JSONObject();
                                obj.put("package", pkg);
                                obj.put("name", labelOf(lai));
                                obj.put("userId", p.userId);
                                obj.put("profileKind", p.kind);
                                obj.put("profileName", p.name);
                                arr.put(obj);
                            }
                        }
                    }
                } catch (Throwable ignored) { }
            }
            PackageManager upm = packageManagerForUser(p.userId);
            List<ResolveInfo> found = queryLauncherActivities(p.userId);
            for (ResolveInfo ri : found) {
                if (ri.activityInfo == null) continue;
                String pkg = ri.activityInfo.packageName;
                if (!seen.add(pkg)) continue;
                JSONObject obj = new JSONObject();
                obj.put("package", pkg);
                obj.put("name", clean(ri.activityInfo.applicationInfo.loadLabel(upm)));
                obj.put("userId", p.userId);
                obj.put("profileKind", p.kind);
                obj.put("profileName", p.name);
                arr.put(obj);
            }
        }
        return arr;
    }

    public String listLauncherAppsTsv() {
        StringBuilder out = new StringBuilder();
        for (ProfileInfo p : listProfiles()) {
            Set<String> seen = new HashSet<>();
            if (p.userId > 0) {
                try {
                    LauncherApps la = (LauncherApps) context.getSystemService(Context.LAUNCHER_APPS_SERVICE);
                    if (la != null) {
                        List<LauncherActivityInfo> activities = la.getActivityList(null, userHandleOf(p.userId));
                        if (activities != null) {
                            for (LauncherActivityInfo lai : activities) {
                                ApplicationInfo ai = lai.getApplicationInfo();
                                String pkg = ai != null ? ai.packageName : lai.getComponentName().getPackageName();
                                if (!seen.add(pkg)) continue;
                                out.append(pkg).append('\t').append(labelOf(lai))
                                        .append('\t').append(p.userId)
                                        .append('\t').append(p.kind)
                                        .append('\t').append(p.name).append('\n');
                            }
                        }
                    }
                } catch (Throwable ignored) { }
            }
            PackageManager upm = packageManagerForUser(p.userId);
            List<ResolveInfo> found = queryLauncherActivities(p.userId);
            for (ResolveInfo ri : found) {
                if (ri.activityInfo == null) continue;
                String pkg = ri.activityInfo.packageName;
                if (!seen.add(pkg)) continue;
                String label = clean(ri.activityInfo.applicationInfo.loadLabel(upm));
                if (p.userId == 0) {
                    out.append(pkg).append('\t').append(label).append('\n');
                } else {
                    out.append(pkg).append('\t').append(label)
                            .append('\t').append(p.userId)
                            .append('\t').append(p.kind)
                            .append('\t').append(p.name).append('\n');
                }
            }
        }
        return out.toString();
    }

    public static final class IconInfo {
        public final String name;
        public final String pngBase64;
        public IconInfo(String name, String pngBase64) { this.name = name; this.pngBase64 = pngBase64; }
    }

    public IconInfo loadIcon(String pkg, int size) {
        return loadIcon(pkg, size, 0);
    }

    @SuppressWarnings("unchecked")
    public IconInfo loadIcon(String pkg, int size, int userId) {
        try {
            if (userId <= 0) {
                ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
                Drawable icon = null;
                Intent launch = pm.getLaunchIntentForPackage(pkg);
                if (launch != null) {
                    try { icon = pm.getActivityIcon(launch); } catch (Exception ignored) { }
                }
                if (icon == null) icon = pm.getApplicationIcon(ai);
                return new IconInfo(clean(pm.getApplicationLabel(ai)), pngBase64(icon, size));
            }

            // Primary: LauncherApps on systemContext (works across profiles even with no_debugging_features).
            try {
                LauncherApps la = (LauncherApps) context.getSystemService(Context.LAUNCHER_APPS_SERVICE);
                if (la != null) {
                    List<LauncherActivityInfo> list = la.getActivityList(pkg, userHandleOf(userId));
                    if (list != null && !list.isEmpty()) {
                        LauncherActivityInfo lai = list.get(0);
                        Drawable icon = null;
                        try { icon = lai.getIcon(0); } catch (Throwable ignored) { }
                        if (icon == null) {
                            try { icon = lai.getBadgedIcon(0); } catch (Throwable ignored) { }
                        }
                        if (icon != null) {
                            return new IconInfo(labelOf(lai), pngBase64(icon, size));
                        }
                    }
                }
            } catch (Throwable ignored) { }

            // Fallback: user-0 metadata (works when app is also installed in personal profile).
            try {
                ApplicationInfo ai0 = pm.getApplicationInfo(pkg, 0);
                Drawable icon0 = null;
                Intent launch0 = pm.getLaunchIntentForPackage(pkg);
                if (launch0 != null) {
                    try { icon0 = pm.getActivityIcon(launch0); } catch (Exception ignored) { }
                }
                if (icon0 == null) icon0 = pm.getApplicationIcon(ai0);
                return new IconInfo(clean(pm.getApplicationLabel(ai0)), pngBase64(icon0, size));
            } catch (Throwable ignored) { }

            ApplicationInfo ai = null;
            try {
                Method m = pm.getClass().getMethod("getApplicationInfoAsUser", String.class, int.class, int.class);
                ai = (ApplicationInfo) m.invoke(pm, pkg, 0, userId);
            } catch (Throwable ignored) { }
            if (ai == null) {
                PackageManager upm = packageManagerForUser(userId);
                ai = upm.getApplicationInfo(pkg, 0);
                return new IconInfo(clean(upm.getApplicationLabel(ai)), pngBase64(upm.getApplicationIcon(ai), size));
            }
            return new IconInfo(clean(pm.getApplicationLabel(ai)), pngBase64(pm.getApplicationIcon(ai), size));
        } catch (Throwable e) {
            System.err.println(pkg + " (user " + userId + "): " + e);
            for (Throwable c = e.getCause(); c != null; c = c.getCause()) {
                System.err.println("  caused by " + c);
            }
            return null;
        }
    }

    /**
     * Avoids {@link LauncherActivityInfo#getLabel()} because Android 17's implementation checks
     * {@code isVisible()} -> {@code Paint.hasGlyph()}, which aborts in {@code app_process} where
     * libhwui's default Typeface is uninitialized.
     */
    private String labelOf(LauncherActivityInfo lai) {
        try {
            ActivityInfo actInfo = lai.getActivityInfo();
            if (actInfo != null) {
                CharSequence label = actInfo.loadLabel(pm);
                String cleaned = clean(label);
                if (!cleaned.isEmpty()) return cleaned;
            }
        } catch (Throwable ignored) { }
        try {
            ApplicationInfo appInfo = lai.getApplicationInfo();
            if (appInfo != null) {
                CharSequence label = appInfo.loadLabel(pm);
                String cleaned = clean(label);
                if (!cleaned.isEmpty()) return cleaned;
            }
        } catch (Throwable ignored) { }
        ComponentName cn = lai.getComponentName();
        return cn != null ? cn.getPackageName() : "";
    }

    /**
     * Launches a package in the specified Android user/profile onto a virtual display.
     * Uses LauncherApps.startMainActivity (via com.android.shell context) first so work profiles
     * with DISALLOW_DEBUGGING_FEATURES (like Shelter) still launch cleanly; falls back to `am start`.
     * Returns null on success, or a concise single-line error message on failure.
     */
    @SuppressWarnings("unchecked")
    public String launchAppForUser(String pkg, int userId, int displayId) {
        if (pkg == null || pkg.isEmpty() || pkg.startsWith("-")) return "Invalid package name.";
        for (int i = 0; i < pkg.length(); i++) {
            char c = pkg.charAt(i);
            boolean ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_';
            if (!ok) return "Invalid package name.";
        }
        if (userId < 0 || displayId < 0) return "Invalid user or display id.";

        UserHandle uh = userHandleOf(userId);
        if (userId > 0 && isQuietModeEnabled(uh)) {
            return "Work profile is paused (quiet mode).";
        }
        ComponentName comp = null;
        String launcherErr = null;
        try {
            LauncherApps la = (LauncherApps) context.getSystemService(Context.LAUNCHER_APPS_SERVICE);
            if (la != null) {
                List<LauncherActivityInfo> list = la.getActivityList(pkg, uh);
                if (list != null && !list.isEmpty()) {
                    comp = list.get(0).getComponentName();
                    Bundle opts = null;
                    if (displayId > 0) {
                        ActivityOptions ao = ActivityOptions.makeBasic();
                        ao.setLaunchDisplayId(displayId);
                        opts = ao.toBundle();
                    }
                    if (startActivityViaILauncherApps(la, comp, uh, opts)) {
                        if (displayId <= 0) return null;
                        int placed = ensureTaskOnDisplay(pkg, userId, displayId);
                        if (placed != 0) return null;
                        launcherErr = "LauncherApps did not start the activity on display " + displayId + ".";
                    }
                }
            }
        } catch (Throwable t) {
            launcherErr = conciseError(t);
        }

        // Secondary fallback: `am start` (covers non-restricted profiles or LauncherApps gaps).
        try {
            List<String> cmd = new ArrayList<>();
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
            cmd.add("-f");
            cmd.add("0x10200000");
            if (comp != null) {
                cmd.add("-n");
                cmd.add(comp.flattenToShortString());
            } else {
                cmd.add("-a");
                cmd.add(Intent.ACTION_MAIN);
                cmd.add("-c");
                cmd.add(Intent.CATEGORY_LAUNCHER);
                cmd.add("-p");
                cmd.add(pkg);
            }
            Process p = new ProcessBuilder(cmd).redirectErrorStream(true).start();
            ByteArrayOutputStream buf = new ByteArrayOutputStream();
            byte[] chunk = new byte[4096];
            try (InputStream in = p.getInputStream()) {
                int n;
                while ((n = in.read(chunk)) >= 0) {
                    if (buf.size() < 64 * 1024) buf.write(chunk, 0, Math.min(n, 64 * 1024 - buf.size()));
                }
            }
            if (!p.waitFor(8, TimeUnit.SECONDS)) {
                p.destroyForcibly();
                return "Launch timed out.";
            }
            String out = buf.toString(StandardCharsets.UTF_8.name());
            if (p.exitValue() == 0 && !out.contains("Error:") && !out.contains("Exception")) {
                return null;
            }
            if (isQuietModeEnabled(uh)) return "Work profile is paused (quiet mode).";
            if (launcherErr != null && !launcherErr.isEmpty()) return launcherErr;
            String first = firstNonStackLine(out);
            return first.isEmpty() ? "Launch failed." : first;
        } catch (Throwable t) {
            if (isQuietModeEnabled(uh)) return "Work profile is paused (quiet mode).";
            if (launcherErr != null && !launcherErr.isEmpty()) return launcherErr;
            return conciseError(t);
        }
    }

    private boolean startActivityViaILauncherApps(LauncherApps la, ComponentName comp, UserHandle uh, Bundle opts) throws Throwable {
        Object svc = null;
        try {
            Field f = findField(la.getClass(), "mService");
            if (f != null) svc = f.get(la);
        } catch (Throwable ignored) { }
        if (svc == null) {
            try {
                Class<?> sm = Class.forName("android.os.ServiceManager");
                IBinder b = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, Context.LAUNCHER_APPS_SERVICE);
                if (b != null) {
                    svc = Class.forName("android.content.pm.ILauncherApps$Stub")
                            .getDeclaredMethod("asInterface", IBinder.class).invoke(null, b);
                }
            } catch (Throwable ignored) { }
        }
        if (svc == null) return false;

        Method target = null;
        for (Method m : svc.getClass().getMethods()) {
            if (!"startActivityAsUser".equals(m.getName())) continue;
            boolean hasComp = false, hasUser = false;
            for (Class<?> pt : m.getParameterTypes()) {
                if (pt == ComponentName.class) hasComp = true;
                else if (pt == UserHandle.class) hasUser = true;
            }
            if (hasComp && hasUser) { target = m; break; }
        }
        if (target == null) return false;

        Class<?>[] pts = target.getParameterTypes();
        Object[] args = new Object[pts.length];
        int stringIdx = 0;
        for (int i = 0; i < pts.length; i++) {
            Class<?> pt = pts[i];
            if (pt == String.class) {
                args[i] = stringIdx++ == 0 ? "com.android.shell" : null;
            } else if (pt == ComponentName.class) {
                args[i] = comp;
            } else if (pt == Rect.class) {
                args[i] = null;
            } else if (pt == Bundle.class) {
                args[i] = opts;
            } else if (pt == UserHandle.class) {
                args[i] = uh;
            } else if (pt.getName().endsWith("IApplicationThread")) {
                // app_process has no registered AMS process, so passing getIApplicationThread() yields pid=-1 -> result code -94.
                args[i] = null;
            } else if (pt == int.class) {
                args[i] = 0;
            } else if (pt == boolean.class) {
                args[i] = false;
            } else {
                args[i] = null;
            }
        }
        target.invoke(svc, args);
        return true;
    }

    /**
     * Verifies via {@code IActivityTaskManager} that a task for {@code pkg} (in {@code userId})
     * actually appears on {@code displayId}, moving an existing task from another display if needed.
     * Returns {@code 1} if confirmed on {@code displayId}, {@code 0} if never found, or {@code -1}
     * when task inspection is unavailable.
     */
    private int ensureTaskOnDisplay(String pkg, int userId, int displayId) {
        Object atm = null;
        try {
            Class<?> sm = Class.forName("android.os.ServiceManager");
            IBinder b = (IBinder) sm.getDeclaredMethod("getService", String.class).invoke(null, "activity_task");
            if (b != null) {
                atm = Class.forName("android.app.IActivityTaskManager$Stub")
                        .getDeclaredMethod("asInterface", IBinder.class).invoke(null, b);
            }
        } catch (Throwable ignored) { }
        if (atm == null) return -1;

        Method listMethod;
        try {
            listMethod = atm.getClass().getMethod("getAllRootTaskInfos");
        } catch (Throwable ignored) {
            return -1;
        }

        Method moveMethod = null;
        try {
            moveMethod = atm.getClass().getMethod("moveRootTaskToDisplay", int.class, int.class);
        } catch (Throwable ignored) { }

        for (int poll = 0; poll < 15; poll++) {
            List<?> infos;
            try {
                infos = (List<?>) listMethod.invoke(atm);
            } catch (Throwable ignored) {
                return poll == 0 ? -1 : 0;
            }
            if (infos != null) {
                for (Object info : infos) {
                    if (info == null) continue;
                    ComponentName top = readComponentField(info, "topActivity");
                    ComponentName base = readComponentField(info, "baseActivity");
                    ComponentName real = readComponentField(info, "realActivity");
                    boolean pkgMatch = (top != null && pkg.equals(top.getPackageName()))
                            || (base != null && pkg.equals(base.getPackageName()))
                            || (real != null && pkg.equals(real.getPackageName()));
                    if (!pkgMatch) continue;
                    int taskUser = readIntField(info, "userId", -1);
                    if (taskUser >= 0 && taskUser != userId) continue;
                    int taskDisplay = readIntField(info, "displayId", -1);
                    if (taskDisplay == displayId) return 1;
                    int taskId = readIntField(info, "taskId", readIntField(info, "id", -1));
                    if (moveMethod != null && taskId >= 0 && taskDisplay >= 0) {
                        try { moveMethod.invoke(atm, taskId, displayId); } catch (Throwable ignored) { }
                    }
                }
            }
            if (poll < 14) {
                try { Thread.sleep(100); } catch (InterruptedException ie) { break; }
            }
        }
        return 0;
    }

    private static ComponentName readComponentField(Object o, String name) {
        try {
            Field f = findField(o.getClass(), name);
            Object v = f != null ? f.get(o) : null;
            return v instanceof ComponentName ? (ComponentName) v : null;
        } catch (Throwable ignored) { return null; }
    }

    private boolean isQuietModeEnabled(UserHandle uh) {
        try {
            UserManager um = (UserManager) context.getSystemService(Context.USER_SERVICE);
            if (um != null) {
                Method m = um.getClass().getMethod("isQuietModeEnabled", UserHandle.class);
                Object v = m.invoke(um, uh);
                return v instanceof Boolean && (Boolean) v;
            }
        } catch (Throwable ignored) { }
        return false;
    }

    private static String conciseError(Throwable t) {
        if (t == null) return "Launch failed.";
        Throwable cause = t.getCause() != null ? t.getCause() : t;
        String msg = cause.getMessage();
        if (msg != null && !msg.trim().isEmpty()) return clean(msg);
        return cause.getClass().getSimpleName();
    }

    private static String firstNonStackLine(String out) {
        if (out == null) return "";
        for (String raw : out.split("\n")) {
            String line = raw.trim();
            if (line.isEmpty() || line.startsWith("at ")) continue;
            return line;
        }
        return "";
    }

    private static int readIntField(Object o, String name, int fallback) {
        try {
            Field f = findField(o.getClass(), name);
            return f != null ? f.getInt(o) : fallback;
        } catch (Throwable ignored) { return fallback; }
    }

    private static String readStringField(Object o, String name, String fallback) {
        try {
            Field f = findField(o.getClass(), name);
            Object v = f != null ? f.get(o) : null;
            return v != null ? v.toString() : fallback;
        } catch (Throwable ignored) { return fallback; }
    }

    private static boolean readBoolMethod(Object o, String name) {
        try {
            Method m = o.getClass().getMethod(name);
            Object v = m.invoke(o);
            return v instanceof Boolean && (Boolean) v;
        } catch (Throwable ignored) { return false; }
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

    public static String clean(CharSequence s) {
        return s == null ? "" : s.toString().replace('\t', ' ').replace('\n', ' ').replace('\r', ' ').trim();
    }

    public static String pngBase64(Drawable d, int size) {
        Bitmap bmp = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(bmp);
        d.setBounds(0, 0, size, size);
        d.draw(c); // adaptive icons draw with the device's own mask shape
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        bmp.compress(Bitmap.CompressFormat.PNG, 100, bytes);
        bmp.recycle();
        return Base64.encodeToString(bytes.toByteArray(), Base64.NO_WRAP);
    }
}
