package io.github.mayerwin.phonestick;

import android.content.Context;
import android.content.SharedPreferences;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.HashSet;
import java.util.Locale;
import java.util.Set;

/** All persistent state. Small, local, never leaves the phone. */
final class Prefs {
    private static final String FILE = "phonestick";
    private static final int LOG_MAX = 60;
    private final SharedPreferences sp;

    Prefs(Context c) {
        sp = c.getSharedPreferences(FILE, Context.MODE_PRIVATE);
    }

    boolean armed() { return sp.getBoolean("armed", false); }
    void armed(boolean v) { sp.edit().putBoolean("armed", v).commit(); }

    /** USB lockdown starts with the first arm, so setup over USB is not cut off midway. */
    boolean lockdownActive() { return sp.getBoolean("lockdownActive", false); }
    void lockdownActive(boolean v) { sp.edit().putBoolean("lockdownActive", v).apply(); }

    boolean allowUsb() { return sp.getBoolean("allowUsb", false); }
    void allowUsb(boolean v) { sp.edit().putBoolean("allowUsb", v).apply(); }

    long attemptHandle() { return sp.getLong("attemptHandle", 0); }
    long attemptAt() { return sp.getLong("attemptAt", 0); }
    int attemptCount() { return sp.getInt("attemptCount", 0); }
    void attempt(long handle, long at, int count) {
        sp.edit().putLong("attemptHandle", handle).putLong("attemptAt", at).putInt("attemptCount", count).apply();
    }

    // apply(), not commit(): one process reads its own writes at once, and Android saves them
    // to disk before a receiver, job or service it woke counts as finished.

    long lastWriteAt() { return sp.getLong("lastWriteAt", 0); }
    void lastWriteAt(long v) { sp.edit().putLong("lastWriteAt", v).apply(); }
    /** True when the last write needs no look again (a re-check or a nudge). */
    boolean lastWriteFinal() { return sp.getBoolean("lastWriteFinal", false); }
    void lastWrite(long at, boolean fin) { sp.edit().putLong("lastWriteAt", at).putBoolean("lastWriteFinal", fin).apply(); }

    /** Quiet re-writes: the network they apply to, and the gap before the next one. */
    long nudgeHandle() { return sp.getLong("nudgeHandle", 0); }
    long nudgeGap() { return sp.getLong("nudgeGap", 0); }
    void nudge(long handle, long gap) { sp.edit().putLong("nudgeHandle", handle).putLong("nudgeGap", gap).apply(); }

    /** A switch-off whose write has not gone through yet (see Access.disarm). */
    boolean pendingOff() { return sp.getBoolean("pendingOff", false); }
    /** Set with commit(): it must be on disk before the write it guards, in case the app dies. */
    void pendingOff(boolean v) {
        if (v) sp.edit().putBoolean("pendingOff", true).commit();
        else sp.edit().putBoolean("pendingOff", false).apply();
    }


    /** Whether our tile is in Quick Settings (from the tile's added/removed callbacks). */
    boolean tileAdded() { return sp.getBoolean("tileAdded", false); }
    void tileAdded(boolean v) { sp.edit().putBoolean("tileAdded", v).apply(); }

    boolean askedTile() { return sp.getBoolean("askedTile", false); }
    void askedTile(boolean v) { sp.edit().putBoolean("askedTile", v).apply(); }

    // ------------------------------------------------------------ event log

    /** Appends one line to a small on-phone event log (newest last), to diagnose drops. */
    private static final Object LOG_LOCK = new Object();

    void log(String what) {
        synchronized (LOG_LOCK) { append(what); }
    }

    private void append(String what) {
        String old = sp.getString("log", "");
        String line = new SimpleDateFormat("MM-dd HH:mm:ss", Locale.US).format(new Date()) + "  " + what;
        String[] lines = old.isEmpty() ? new String[0] : old.split("\n");
        StringBuilder sb = new StringBuilder();
        for (int i = Math.max(0, lines.length - (LOG_MAX - 1)); i < lines.length; i++) sb.append(lines[i]).append('\n');
        sb.append(line);
        sp.edit().putString("log", sb.toString()).apply();
    }

    String log() { return sp.getString("log", ""); }

    // ------------------------------------------------------------ approved networks

    /** Approved networks, stored as "fingerprint|label". */
    Set<String> approved() {
        return new HashSet<>(sp.getStringSet("approved", new HashSet<>()));
    }

    boolean isApproved(String fingerprint) {
        if (fingerprint == null) return false;
        for (String e : approved()) {
            if (e.startsWith(fingerprint + "|")) return true;
        }
        return false;
    }

    /** True if any of the network's fingerprints (current or older formula) was approved. */
    boolean isApproved(String[] fingerprints) {
        for (String f : fingerprints) if (isApproved(f)) return true;
        return false;
    }

    void approve(String fingerprint, String label) {
        if (fingerprint == null || isApproved(fingerprint)) return;
        Set<String> s = approved();
        s.add(fingerprint + "|" + label);
        sp.edit().putStringSet("approved", s).apply();
    }

    // ------------------------------------------------------------ declined look-alikes

    /** How long a declined network stays declined (switching access on clears it at once). */
    private static final long DECLINE_MS = 30L * 24 * 3600 * 1000;

    /** Network signatures where Wireless debugging ran: the user's own access points. */
    boolean trusted(String sig) { return sig != null && sp.getStringSet("trusted", new HashSet<>()).contains(sig); }

    void trust(String sig) {
        if (sig == null || trusted(sig)) return;
        Set<String> s = new HashSet<>(sp.getStringSet("trusted", new HashSet<>()));
        s.add(sig);
        sp.edit().putStringSet("trusted", s).apply();
    }

    /** True if the user declined Android's prompt on this look-alike network (in the last 30 days). */
    boolean declined(String sig, long now) {
        if (sig == null) return false;
        for (String e : sp.getStringSet("declined", new HashSet<>())) {
            int bar = e.indexOf('|');
            if (bar > 0 && e.substring(0, bar).equals(sig)) {
                try { return now - Long.parseLong(e.substring(bar + 1)) < DECLINE_MS; } catch (NumberFormatException x) { return false; }
            }
        }
        return false;
    }

    void decline(String sig, long now) {
        if (sig == null) return;
        Set<String> s = new HashSet<>();
        for (String e : sp.getStringSet("declined", new HashSet<>())) if (!e.startsWith(sig + "|")) s.add(e);
        s.add(sig + "|" + now);
        sp.edit().putStringSet("declined", s).apply();
    }

    void undecline(String sig) {
        if (sig == null) return;
        Set<String> s = new HashSet<>();
        for (String e : sp.getStringSet("declined", new HashSet<>())) if (!e.startsWith(sig + "|")) s.add(e);
        sp.edit().putStringSet("declined", s).apply();
    }

    void clearDeclined() { sp.edit().remove("declined").apply(); }

    void forget(String entry) {
        Set<String> s = approved();
        s.remove(entry);
        sp.edit().putStringSet("approved", s).apply();
    }
}
