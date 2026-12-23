package com.wifimic.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;

import java.util.UUID;

public final class Prefs {
    private static final String NAME = "wifimic_prefs";
    private static final String KEY_PHONE_ID = "phone_id";
    private static final String KEY_PC_ID = "pc_id";
    private static final String KEY_PC_NAME = "pc_name";
    private static final String KEY_PC_IP = "pc_ip";
    private static final String KEY_PAIR_TOKEN = "pair_token";
    private static final String KEY_VOICE_PROC = "voice_proc";
    private static final String KEY_AUTO_ENABLED = "auto_enabled";

    private Prefs() {}

    private static SharedPreferences sp(Context ctx) {
        return ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE);
    }

    public static synchronized String getPhoneId(Context ctx) {
        SharedPreferences p = sp(ctx);
        String id = p.getString(KEY_PHONE_ID, null);
        if (id == null || id.isEmpty()) {
            id = UUID.randomUUID().toString().replace("-", "").substring(0, 16);
            p.edit().putString(KEY_PHONE_ID, id).apply();
        }
        return id;
    }

    public static String getPhoneName() {
        String model = Build.MODEL != null ? Build.MODEL.trim() : "Android";
        String mfg = Build.MANUFACTURER != null ? Build.MANUFACTURER.trim() : "";
        String combined = model;
        if (!mfg.isEmpty() && !model.toLowerCase().startsWith(mfg.toLowerCase())) {
            combined = mfg + " " + model;
        }
        return combined.replace('\t', ' ').replace('\n', ' ').replace('\r', ' ');
    }

    public static boolean isPaired(Context ctx) {
        SharedPreferences p = sp(ctx);
        String pcId = p.getString(KEY_PC_ID, "");
        String token = p.getString(KEY_PAIR_TOKEN, "");
        return !pcId.isEmpty() && !token.isEmpty();
    }

    public static void savePairing(Context ctx, String pcId, String pcName, String pcIp, String token) {
        sp(ctx).edit()
                .putString(KEY_PC_ID, pcId)
                .putString(KEY_PC_NAME, pcName)
                .putString(KEY_PC_IP, pcIp)
                .putString(KEY_PAIR_TOKEN, token)
                .putBoolean(KEY_AUTO_ENABLED, true)
                .apply();
    }

    public static void updateLastPcIp(Context ctx, String pcIp) {
        if (pcIp != null && !pcIp.isEmpty()) {
            sp(ctx).edit().putString(KEY_PC_IP, pcIp).apply();
        }
    }

    public static void clearPairing(Context ctx) {
        sp(ctx).edit()
                .remove(KEY_PC_ID)
                .remove(KEY_PC_NAME)
                .remove(KEY_PC_IP)
                .remove(KEY_PAIR_TOKEN)
                .apply();
    }

    public static String getPcId(Context ctx) { return sp(ctx).getString(KEY_PC_ID, ""); }
    public static String getPcName(Context ctx) { return sp(ctx).getString(KEY_PC_NAME, ""); }
    public static String getPcIp(Context ctx) { return sp(ctx).getString(KEY_PC_IP, ""); }
    public static String getPairToken(Context ctx) { return sp(ctx).getString(KEY_PAIR_TOKEN, ""); }

    public static boolean isVoiceProcessingEnabled(Context ctx) {
        return sp(ctx).getBoolean(KEY_VOICE_PROC, true);
    }

    public static void setVoiceProcessingEnabled(Context ctx, boolean enabled) {
        sp(ctx).edit().putBoolean(KEY_VOICE_PROC, enabled).apply();
    }

    public static boolean isAutoEnabled(Context ctx) {
        return sp(ctx).getBoolean(KEY_AUTO_ENABLED, true);
    }

    public static void setAutoEnabled(Context ctx, boolean enabled) {
        sp(ctx).edit().putBoolean(KEY_AUTO_ENABLED, enabled).apply();
    }
}
