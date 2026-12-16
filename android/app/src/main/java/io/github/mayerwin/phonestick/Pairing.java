package io.github.mayerwin.phonestick;

import android.app.Activity;
import android.content.ComponentName;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.os.Bundle;
import android.provider.Settings;
import android.service.quicksettings.TileService;
import android.widget.Toast;

import java.util.List;

/**
 * Opens Android's Wireless debugging page, where "Pair device with QR code" is, without the
 * trip through Developer options. Android has no public intent for that page, so the way in
 * is the one a long press on its Quick Settings tile uses: the Settings app's tile gateway,
 * told which tile was pressed. Then Developer options with the entry highlighted, then
 * Developer options, then Settings.
 */
final class Pairing {
    private static final String SETTINGS = "com.android.settings";

    private Pairing() { }

    static void openWirelessDebugging(Activity a) {
        ComponentName tile = wirelessTile(a);
        if (tile != null) {
            Intent gw = new Intent(TileService.ACTION_QS_TILE_PREFERENCES)
                    .setComponent(new ComponentName(SETTINGS, SETTINGS + ".qstile.QSTileLongPressGatewayActivity"))
                    .putExtra(Intent.EXTRA_COMPONENT_NAME, tile);
            if (start(a, gw)) { Toast.makeText(a, R.string.pair_toast, Toast.LENGTH_LONG).show(); return; }
        }
        Intent dev = new Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS);
        Bundle args = new Bundle();
        args.putString(":settings:fragment_args_key", "toggle_adb_wireless");
        dev.putExtra(":settings:fragment_args_key", "toggle_adb_wireless");
        dev.putExtra(":settings:show_fragment_args", args);
        if (start(a, dev) || start(a, new Intent(Settings.ACTION_SETTINGS)))
            Toast.makeText(a, R.string.pair_toast_dev, Toast.LENGTH_LONG).show();
    }

    /** The Settings app's Wireless debugging tile (its class name differs between versions). */
    private static ComponentName wirelessTile(Activity a) {
        try {
            List<ResolveInfo> l = a.getPackageManager().queryIntentServices(
                    new Intent(TileService.ACTION_QS_TILE).setPackage(SETTINGS),
                    PackageManager.MATCH_DISABLED_COMPONENTS);
            for (ResolveInfo r : l) {
                String n = r.serviceInfo.name;
                if (n.contains("WirelessDebugging")) return new ComponentName(SETTINGS, n);
            }
        } catch (Exception ignored) { }
        return null;
    }

    private static boolean start(Activity a, Intent i) {
        try {
            a.startActivity(i);
            return true;
        } catch (Exception e) {
            return false;
        }
    }
}
