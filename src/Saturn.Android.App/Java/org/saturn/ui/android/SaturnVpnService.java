package org.saturn.ui.android;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.VpnService;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import org.json.JSONArray;
import org.json.JSONObject;
import org.saturn.core.SaturnClient;

/**
 * Android VpnService powered directly by native SATURN v1.0 (`libsaturn_android.so`).
 */
public final class SaturnVpnService extends VpnService {
    public static final String ACTION_START = "org.saturn.ui.android.START";
    public static final String ACTION_STOP = "org.saturn.ui.android.STOP";
    public static final String ACTION_STATE = "org.saturn.ui.android.VPN_STATE";
    public static final String PERMISSION_STATE = "org.saturn.ui.android.permission.VPN_STATE";
    public static final String EXTRA_CONFIG_JSON = "config_json";
    public static final String EXTRA_STATE = "state";
    public static final String EXTRA_ERROR = "error";
    private static final String CHANNEL_ID = "saturn_vpn";
    private static final String ALWAYS_ON_PREFS = "saturn_vpn_always_on";
    private static final String PREF_CIPHERTEXT = "cfg_ct";
    private static final String PREF_IV = "cfg_iv";
    private static final String ALWAYS_ON_KEY_ALIAS = "org.saturn.ui.always_on_key";

    private static volatile SaturnClient activeClient;
    private static volatile int currentState = SaturnClient.STATE_DISCONNECTED;
    private static volatile String currentProfileId = "";
    private static volatile String currentError;

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private SaturnClient client;
    private ParcelFileDescriptor tunInterface;
    private ConnectivityManager.NetworkCallback networkCallback;
    private volatile long activeSessionToken;

    public static long[] getCurrentStats() {
        SaturnClient c = activeClient;
        return c != null ? c.getStats() : new long[6];
    }

    public static String getCurrentStatsCsv() {
        long[] s = getCurrentStats();
        return s[0] + "," + s[1] + "," + s[2] + "," + s[3] + "," + s[4] + "," + s[5];
    }

    public static String getCurrentStateSummary() {
        String pid = currentProfileId != null ? currentProfileId : "";
        String err = currentError != null ? currentError : "";
        return currentState + "|" + pid + "|" + err;
    }

    public static void clearPersistedConfig(Context context) {
        try {
            SharedPreferences prefs = context.getSharedPreferences(ALWAYS_ON_PREFS, MODE_PRIVATE);
            prefs.edit().remove(PREF_CIPHERTEXT).remove(PREF_IV).apply();
        } catch (Throwable ignored) {
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        String action = intent.getAction();
        if (ACTION_STOP.equals(action)) {
            stopTunnel(true);
            stopForegroundCompat();
            stopSelf();
            return START_NOT_STICKY;
        }
        String configJson = intent.getStringExtra(EXTRA_CONFIG_JSON);
        if (configJson != null && !configJson.isEmpty()) {
            startForeground(1, buildNotification("Connecting…"));
            startTunnel(configJson);
            return START_NOT_STICKY;
        }
        if (VpnService.SERVICE_INTERFACE.equals(action)) {
            startForeground(1, buildNotification("Connecting…"));
            String persisted = loadPersistedConfig();
            if (persisted != null && !persisted.isEmpty()) {
                startTunnel(persisted);
            } else {
                broadcastState(SaturnClient.STATE_FAILED, "Open Saturn and select a server first.");
                stopForegroundCompat();
                stopSelf();
            }
            return START_NOT_STICKY;
        }
        stopSelf();
        return START_NOT_STICKY;
    }

    private synchronized void startTunnel(String wrapperJson) {
        stopTunnel(false);
        try {
            JSONObject obj = new JSONObject(wrapperJson);
            String coreJson = obj.optString("ConfigJson", wrapperJson);
            String profileId = obj.optString("ProfileId", "");
            int mtu = obj.optInt("Mtu", 1350);
            boolean allowIpv6 = obj.optBoolean("AllowIpv6", true);

            Builder builder = new Builder()
                    .setSession(obj.optString("ProfileName", "Saturn"))
                    .setMtu(Math.max(576, Math.min(1500, mtu)))
                    .addAddress("172.20.2.13", 32);

            if (allowIpv6) {
                builder.addAddress("fdfd:29::2", 64);
            }

            int addedDns = 0;
            JSONArray dns = obj.optJSONArray("DnsUpstreams");
            if (dns != null && dns.length() > 0) {
                for (int i = 0; i < dns.length(); i++) {
                    String host = stripDnsPort(dns.optString(i, ""));
                    if (host == null) continue;
                    if (!allowIpv6 && host.indexOf(':') >= 0) continue;
                    try {
                        builder.addDnsServer(host);
                        addedDns++;
                    } catch (IllegalArgumentException ignored) {
                    }
                }
            }
            if (addedDns == 0) {
                builder.addDnsServer("1.1.1.1");
                builder.addDnsServer("1.0.0.1");
            }

            int addedRoutes = 0;
            JSONArray routes = obj.optJSONArray("IncludedRoutes");
            if (routes != null && routes.length() > 0) {
                for (int i = 0; i < routes.length(); i++) {
                    String cidr = routes.optString(i, "").trim();
                    if (!allowIpv6 && cidr.indexOf(':') >= 0) continue;
                    int slash = cidr.indexOf('/');
                    if (slash > 0) {
                        try {
                            builder.addRoute(cidr.substring(0, slash), Integer.parseInt(cidr.substring(slash + 1)));
                            addedRoutes++;
                        } catch (IllegalArgumentException ignored) {
                        }
                    }
                }
            }
            if (addedRoutes == 0) {
                builder.addRoute("0.0.0.0", 0);
                if (allowIpv6) {
                    builder.addRoute("2000::", 3);
                }
            }

            // Do not call allowBypass(): disallow bypass while tunnel is active.
            // Full system-wide "Block connections without VPN" is enforced via Android OS VPN settings.
            builder.addDisallowedApplication(getPackageName());
            tunInterface = builder.establish();
            if (tunInterface == null) {
                broadcastState(SaturnClient.STATE_FAILED, "VPN interface unavailable");
                stopForegroundCompat();
                stopSelf();
                return;
            }

            savePersistedConfig(wrapperJson);
            final long sessionToken = ++activeSessionToken;
            currentProfileId = profileId;

            final SaturnClient newClient = new SaturnClient(coreJson, new SaturnClient.Listener() {
                @Override
                public boolean protectSocket(int fd) {
                    return SaturnVpnService.this.protect(fd);
                }

                @Override
                public void onStateChanged(int state, String detail) {
                    if (sessionToken != activeSessionToken) {
                        return;
                    }
                    String label;
                    if (state == SaturnClient.STATE_CONNECTED) {
                        label = "Connected";
                    } else if (state == SaturnClient.STATE_CONNECTING) {
                        label = "Connecting…";
                    } else if (state == SaturnClient.STATE_RECONNECTING) {
                        label = "Reconnecting…";
                    } else if (state == SaturnClient.STATE_FAILED) {
                        label = "Connection failed";
                    } else {
                        label = "Disconnected";
                    }
                    updateNotification(label);
                    broadcastState(state, detail);
                    if (state == SaturnClient.STATE_FAILED || state == SaturnClient.STATE_DISCONNECTED) {
                        mainHandler.post(() -> {
                            synchronized (SaturnVpnService.this) {
                                if (sessionToken == activeSessionToken) {
                                    stopTunnel(false);
                                    stopForegroundCompat();
                                    stopSelf();
                                }
                            }
                        });
                    }
                }
            });
            client = newClient;
            activeClient = newClient;

            int fd = tunInterface.detachFd();
            tunInterface = null;
            if (!newClient.start(fd)) {
                broadcastState(SaturnClient.STATE_FAILED, "Native Saturn tunnel failed to start");
                stopTunnel(false);
                stopForegroundCompat();
                stopSelf();
                return;
            }
            registerNetworkCallback(newClient, sessionToken);
        } catch (Exception ex) {
            broadcastState(SaturnClient.STATE_FAILED, ex.getMessage());
            stopTunnel(false);
            stopForegroundCompat();
            stopSelf();
        }
    }

    private synchronized void stopTunnel(boolean emitDisconnected) {
        activeSessionToken++;
        unregisterNetworkCallback();
        SaturnClient c = client;
        client = null;
        activeClient = null;
        if (c != null) {
            try { c.stop(); } catch (Throwable ignored) {}
            try { c.close(); } catch (Throwable ignored) {}
        }
        if (tunInterface != null) {
            try { tunInterface.close(); } catch (Throwable ignored) {}
            tunInterface = null;
        }
        currentProfileId = "";
        if (emitDisconnected) {
            broadcastState(SaturnClient.STATE_DISCONNECTED, null);
        } else if (currentState != SaturnClient.STATE_FAILED) {
            currentState = SaturnClient.STATE_DISCONNECTED;
            currentError = null;
        }
    }

    private void registerNetworkCallback(final SaturnClient targetClient, final long sessionToken) {
        ConnectivityManager cm = (ConnectivityManager) getSystemService(CONNECTIVITY_SERVICE);
        if (cm == null) return;
        networkCallback = new ConnectivityManager.NetworkCallback() {
            @Override
            public void onAvailable(Network network) {
                if (sessionToken == activeSessionToken) {
                    targetClient.notifyNetworkChange(true);
                }
            }

            @Override
            public void onLost(Network network) {
                if (sessionToken == activeSessionToken) {
                    targetClient.notifyNetworkChange(false);
                }
            }
        };
        cm.registerDefaultNetworkCallback(networkCallback);
    }

    private void unregisterNetworkCallback() {
        if (networkCallback == null) return;
        ConnectivityManager cm = (ConnectivityManager) getSystemService(CONNECTIVITY_SERVICE);
        if (cm != null) {
            try { cm.unregisterNetworkCallback(networkCallback); } catch (Throwable ignored) {}
        }
        networkCallback = null;
    }

    private void broadcastState(int state, String error) {
        currentState = state;
        currentError = error;
        Intent i = new Intent(ACTION_STATE);
        i.setPackage(getPackageName());
        i.putExtra(EXTRA_STATE, state);
        if (error != null) i.putExtra(EXTRA_ERROR, error);
        sendBroadcast(i, PERMISSION_STATE);
    }

    private Notification buildNotification(String text) {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && nm != null) {
            nm.createNotificationChannel(new NotificationChannel(CHANNEL_ID, "Saturn VPN", NotificationManager.IMPORTANCE_LOW));
        }
        Intent openIntent = getPackageManager().getLaunchIntentForPackage(getPackageName());
        if (openIntent == null) {
            openIntent = new Intent(Intent.ACTION_MAIN)
                    .addCategory(Intent.CATEGORY_LAUNCHER)
                    .setPackage(getPackageName());
        }
        PendingIntent pi = PendingIntent.getActivity(this, 0, openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
        int iconId = getResources().getIdentifier("ic_vpn_notification", "drawable", getPackageName());
        if (iconId == 0) {
            iconId = android.R.drawable.ic_lock_lock;
        }
        Notification.Builder nb = createNotificationBuilder();
        return nb.setContentTitle("Saturn VPN")
                .setContentText(text)
                .setSmallIcon(iconId)
                .setContentIntent(pi)
                .setOngoing(true)
                .build();
    }

    @SuppressWarnings("deprecation")
    private Notification.Builder createNotificationBuilder() {
        return Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
                ? new Notification.Builder(this, CHANNEL_ID)
                : new Notification.Builder(this);
    }

    private void updateNotification(String text) {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        if (nm != null) nm.notify(1, buildNotification(text));
    }

    @SuppressWarnings("deprecation")
    private void stopForegroundCompat() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            stopForeground(STOP_FOREGROUND_REMOVE);
        } else {
            stopForeground(true);
        }
    }

    static String stripDnsPort(String raw) {
        if (raw == null) return null;
        String trimmed = raw.trim();
        if (trimmed.isEmpty() || trimmed.contains("://")) return null;
        if (trimmed.startsWith("[")) {
            int close = trimmed.indexOf(']');
            if (close > 1) {
                String inner = trimmed.substring(1, close).trim();
                return inner.isEmpty() ? null : inner;
            }
            return null;
        }
        int firstColon = trimmed.indexOf(':');
        if (firstColon < 0) return trimmed;
        int secondColon = trimmed.indexOf(':', firstColon + 1);
        if (secondColon >= 0) {
            // Unbracketed IPv6 literal without port.
            return trimmed;
        }
        String host = trimmed.substring(0, firstColon).trim();
        return host.isEmpty() ? null : host;
    }

    private SecretKey getOrCreateAlwaysOnKey() throws Exception {
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        if (!ks.containsAlias(ALWAYS_ON_KEY_ALIAS)) {
            KeyGenerator keyGen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
            KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                    ALWAYS_ON_KEY_ALIAS,
                    KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build();
            keyGen.init(spec);
            keyGen.generateKey();
        }
        return (SecretKey) ks.getKey(ALWAYS_ON_KEY_ALIAS, null);
    }

    private void savePersistedConfig(String wrapperJson) {
        try {
            SecretKey key = getOrCreateAlwaysOnKey();
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, key);
            byte[] ct = cipher.doFinal(wrapperJson.getBytes(StandardCharsets.UTF_8));
            byte[] iv = cipher.getIV();
            SharedPreferences prefs = getSharedPreferences(ALWAYS_ON_PREFS, MODE_PRIVATE);
            prefs.edit()
                    .putString(PREF_CIPHERTEXT, Base64.encodeToString(ct, Base64.NO_WRAP))
                    .putString(PREF_IV, Base64.encodeToString(iv, Base64.NO_WRAP))
                    .apply();
        } catch (Throwable ignored) {
            // Fail closed: never persist unencrypted tunnel secrets.
        }
    }

    private String loadPersistedConfig() {
        try {
            SharedPreferences prefs = getSharedPreferences(ALWAYS_ON_PREFS, MODE_PRIVATE);
            String ctB64 = prefs.getString(PREF_CIPHERTEXT, null);
            String ivB64 = prefs.getString(PREF_IV, null);
            if (ctB64 == null || ivB64 == null || ctB64.isEmpty() || ivB64.isEmpty()) {
                return null;
            }
            KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
            ks.load(null);
            if (!ks.containsAlias(ALWAYS_ON_KEY_ALIAS)) {
                return null;
            }
            SecretKey key = (SecretKey) ks.getKey(ALWAYS_ON_KEY_ALIAS, null);
            if (key == null) return null;
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, Base64.decode(ivB64, Base64.DEFAULT)));
            byte[] pt = cipher.doFinal(Base64.decode(ctB64, Base64.DEFAULT));
            return new String(pt, StandardCharsets.UTF_8);
        } catch (Throwable ignored) {
            return null;
        }
    }

    @Override
    public synchronized void onDestroy() {
        if (client != null || tunInterface != null) {
            stopTunnel(true);
        }
        super.onDestroy();
    }
}
