package com.wifimic.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.provider.Settings;

public class BootReceiver extends BroadcastReceiver {
    private static final String CHANNEL_BOOT = "wifimic_boot";

    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null) return;
        String action = intent.getAction();
        if (!Intent.ACTION_BOOT_COMPLETED.equals(action)
                && !Intent.ACTION_LOCKED_BOOT_COMPLETED.equals(action)
                && !Intent.ACTION_MY_PACKAGE_REPLACED.equals(action)) {
            return;
        }

        if (!Prefs.isPaired(context) || !Prefs.isAutoEnabled(context)) {
            return;
        }

        // On Android < 14, or Android 14+ when SYSTEM_ALERT_WINDOW is granted, we can start microphone FGS from background.
        boolean canStartDirectly = Build.VERSION.SDK_INT < 34 || Settings.canDrawOverlays(context);
        if (canStartDirectly) {
            try {
                Intent svc = new Intent(context, MicStreamService.class);
                context.startForegroundService(svc);
                return;
            } catch (Exception ignored) {
                // Fall through to 1-tap resume notification if OS blocks background FGS start
            }
        }

        postResumeNotification(context);
    }

    private void postResumeNotification(Context ctx) {
        NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
        if (nm == null) return;

        NotificationChannel ch = new NotificationChannel(
                CHANNEL_BOOT,
                "WiFiMic Auto-Start",
                NotificationManager.IMPORTANCE_DEFAULT);
        nm.createNotificationChannel(ch);

        Intent openIntent = new Intent(ctx, MainActivity.class);
        openIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        openIntent.putExtra("auto_start_and_finish", true);

        PendingIntent pi = PendingIntent.getActivity(
                ctx, 1001, openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);

        Notification notif = new Notification.Builder(ctx, CHANNEL_BOOT)
                .setSmallIcon(R.drawable.ic_mic_notif)
                .setContentTitle("WiFiMic Ready")
                .setContentText("Tap once after reboot to resume auto-connect to " + Prefs.getPcName(ctx))
                .setContentIntent(pi)
                .setAutoCancel(true)
                .build();

        nm.notify(1002, notif);
    }
}
