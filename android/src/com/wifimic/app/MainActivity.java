package com.wifimic.app;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PowerManager;
import android.provider.Settings;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

public class MainActivity extends Activity implements MicStreamService.StatusListener {
    private static final int REQ_MIC = 101;
    private static final int REQ_NOTIF = 102;

    private TextView _tvStatusTitle;
    private TextView _tvStatusSub;
    private LinearLayout _permContainer;
    private LinearLayout _pairedContainer;
    private TextView _tvPairedPc;
    private Button _btnMute;
    private Button _btnUnpair;
    private LinearLayout _pairContainer;
    private LinearLayout _hostsList;
    private Button _btnScan;
    private CheckBox _chkVoiceProc;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        if (getIntent() != null && getIntent().getBooleanExtra("auto_start_and_finish", false)) {
            if (Prefs.isPaired(this) && hasMicPermission()) {
                startMicService();
                finish();
                return;
            }
        }

        buildUi();
        refreshPermissionsUi();
        refreshPairingUi();

        if (Prefs.isPaired(this) && hasMicPermission()) {
            startMicService();
        } else if (DiscoveryClient.isWifiConnected(this)) {
            scanForPcs();
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        MicStreamService.addListener(this);
        refreshPermissionsUi();
        refreshPairingUi();
        updateIdleSubtitle();
    }

    @Override
    protected void onPause() {
        MicStreamService.removeListener(this);
        super.onPause();
    }

    private void buildUi() {
        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(Color.parseColor("#F3F4F6"));

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        int pad = dp(16);
        root.setPadding(pad, pad, pad, pad);
        scroll.addView(root);

        // Header Status Card
        LinearLayout statusCard = makeCard(root);
        _tvStatusTitle = new TextView(this);
        _tvStatusTitle.setTextSize(18);
        _tvStatusTitle.setTypeface(Typeface.DEFAULT_BOLD);
        _tvStatusTitle.setTextColor(Color.parseColor("#111827"));
        _tvStatusTitle.setText("WiFiMic Setup");
        statusCard.addView(_tvStatusTitle);

        _tvStatusSub = new TextView(this);
        _tvStatusSub.setTextSize(13);
        _tvStatusSub.setTextColor(Color.parseColor("#4B5563"));
        _tvStatusSub.setPadding(0, dp(4), 0, 0);
        _tvStatusSub.setText("Grant permissions once and pair your PC. After that, WiFiMic auto-connects on the same Wi-Fi without opening the app.");
        statusCard.addView(_tvStatusSub);

        // One-Time Permissions Card
        LinearLayout permCard = makeCard(root);
        TextView permTitle = new TextView(this);
        permTitle.setText("1. One-Time Permissions");
        permTitle.setTextSize(15);
        permTitle.setTypeface(Typeface.DEFAULT_BOLD);
        permTitle.setTextColor(Color.parseColor("#111827"));
        permCard.addView(permTitle);

        _permContainer = new LinearLayout(this);
        _permContainer.setOrientation(LinearLayout.VERTICAL);
        _permContainer.setPadding(0, dp(8), 0, 0);
        permCard.addView(_permContainer);

        // Paired Controls Card (visible when paired)
        _pairedContainer = makeCard(root);
        TextView pairedTitle = new TextView(this);
        pairedTitle.setText("2. Paired PC (Auto-Connect Active)");
        pairedTitle.setTextSize(15);
        pairedTitle.setTypeface(Typeface.DEFAULT_BOLD);
        pairedTitle.setTextColor(Color.parseColor("#166534"));
        _pairedContainer.addView(pairedTitle);

        _tvPairedPc = new TextView(this);
        _tvPairedPc.setTextSize(14);
        _tvPairedPc.setTextColor(Color.parseColor("#1F2937"));
        _tvPairedPc.setPadding(0, dp(6), 0, dp(10));
        _pairedContainer.addView(_tvPairedPc);

        TextView closeHint = new TextView(this);
        closeHint.setTextSize(13);
        closeHint.setTextColor(Color.parseColor("#065F46"));
        closeHint.setText("You can close this screen now. Whenever your phone joins the same Wi-Fi as your paired PC, the mic connects automatically.");
        closeHint.setPadding(0, 0, 0, dp(10));
        _pairedContainer.addView(closeHint);

        LinearLayout btnRow = new LinearLayout(this);
        btnRow.setOrientation(LinearLayout.HORIZONTAL);
        _btnMute = new Button(this);
        _btnMute.setText("Mute Mic");
        _btnMute.setOnClickListener(v -> {
            Intent i = new Intent(this, MicStreamService.class).setAction(MicStreamService.ACTION_TOGGLE_MUTE);
            startForegroundService(i);
        });
        btnRow.addView(_btnMute, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));

        _btnUnpair = new Button(this);
        _btnUnpair.setText("Unpair PC");
        _btnUnpair.setOnClickListener(v -> {
            Prefs.clearPairing(this);
            stopService(new Intent(this, MicStreamService.class));
            refreshPairingUi();
            scanForPcs();
        });
        btnRow.addView(_btnUnpair, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));
        _pairedContainer.addView(btnRow);

        // Discovery & Pair Card (visible when unpaired)
        _pairContainer = makeCard(root);
        TextView pairTitle = new TextView(this);
        pairTitle.setText("2. Pair With Your Windows PC");
        pairTitle.setTextSize(15);
        pairTitle.setTypeface(Typeface.DEFAULT_BOLD);
        pairTitle.setTextColor(Color.parseColor("#111827"));
        _pairContainer.addView(pairTitle);

        TextView pairSub = new TextView(this);
        pairSub.setText("Make sure WiFiMic.exe is open on your Windows PC on the same Wi-Fi.");
        pairSub.setTextSize(13);
        pairSub.setTextColor(Color.parseColor("#4B5563"));
        pairSub.setPadding(0, dp(4), 0, dp(8));
        _pairContainer.addView(pairSub);

        LinearLayout scanRow = new LinearLayout(this);
        scanRow.setOrientation(LinearLayout.HORIZONTAL);
        _btnScan = new Button(this);
        _btnScan.setText("Scan Wi-Fi for PCs");
        _btnScan.setOnClickListener(v -> scanForPcs());
        scanRow.addView(_btnScan, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));

        Button btnManual = new Button(this);
        btnManual.setText("Enter IP");
        btnManual.setOnClickListener(v -> showManualIpDialog());
        scanRow.addView(btnManual);
        _pairContainer.addView(scanRow);

        _hostsList = new LinearLayout(this);
        _hostsList.setOrientation(LinearLayout.VERTICAL);
        _hostsList.setPadding(0, dp(8), 0, 0);
        _pairContainer.addView(_hostsList);

        // Options Card
        LinearLayout optCard = makeCard(root);
        TextView optTitle = new TextView(this);
        optTitle.setText("Audio Options");
        optTitle.setTextSize(15);
        optTitle.setTypeface(Typeface.DEFAULT_BOLD);
        optTitle.setTextColor(Color.parseColor("#111827"));
        optCard.addView(optTitle);

        _chkVoiceProc = new CheckBox(this);
        _chkVoiceProc.setText("Echo & Noise Reduction (recommended for calls)");
        _chkVoiceProc.setChecked(Prefs.isVoiceProcessingEnabled(this));
        _chkVoiceProc.setOnCheckedChangeListener((btn, checked) -> Prefs.setVoiceProcessingEnabled(this, checked));
        optCard.addView(_chkVoiceProc);

        setContentView(scroll);
    }

    private LinearLayout makeCard(LinearLayout parent) {
        LinearLayout card = new LinearLayout(this);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setBackgroundColor(Color.WHITE);
        int p = dp(14);
        card.setPadding(p, p, p, p);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = dp(12);
        parent.addView(card, lp);
        return card;
    }

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    private boolean hasMicPermission() {
        return checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED;
    }

    private boolean hasNotifPermission() {
        if (Build.VERSION.SDK_INT < 33) return true;
        return checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED;
    }

    private boolean isBatteryUnrestricted() {
        PowerManager pm = (PowerManager) getSystemService(POWER_SERVICE);
        return pm != null && pm.isIgnoringBatteryOptimizations(getPackageName());
    }

    private void refreshPermissionsUi() {
        _permContainer.removeAllViews();

        addPermRow("Microphone Access (Required)", hasMicPermission(), () ->
                requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO}, REQ_MIC));

        if (Build.VERSION.SDK_INT >= 33) {
            addPermRow("Background Status Notification", hasNotifPermission(), () ->
                    requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_NOTIF));
        }

        addPermRow("Unrestricted Background Battery", isBatteryUnrestricted(), () -> {
            try {
                Intent i = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS);
                i.setData(Uri.parse("package:" + getPackageName()));
                startActivity(i);
            } catch (Exception e) {
                startActivity(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS));
            }
        });

        if (Build.VERSION.SDK_INT >= 34) {
            addPermRow("Auto-Start After Reboot (Display Over Apps)", Settings.canDrawOverlays(this), () -> {
                Intent i = new Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
                        Uri.parse("package:" + getPackageName()));
                startActivity(i);
            });
        }
    }

    private void addPermRow(String label, boolean granted, Runnable onGrantClick) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(0, dp(4), 0, dp(4));

        TextView tv = new TextView(this);
        tv.setText((granted ? "[OK] " : "[Needed] ") + label);
        tv.setTextColor(granted ? Color.parseColor("#15803D") : Color.parseColor("#B45309"));
        tv.setTextSize(13);
        row.addView(tv, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));

        if (!granted) {
            Button b = new Button(this);
            b.setText("Allow");
            b.setOnClickListener(v -> onGrantClick.run());
            row.addView(b);
        }
        _permContainer.addView(row);
    }

    private void refreshPairingUi() {
        boolean paired = Prefs.isPaired(this);
        _pairedContainer.setVisibility(paired ? View.VISIBLE : View.GONE);
        _pairContainer.setVisibility(paired ? View.GONE : View.VISIBLE);
        if (paired) {
            _tvPairedPc.setText("Paired PC: " + Prefs.getPcName(this) + " (" + Prefs.getPcIp(this) + ")");
        }
    }

    private void scanForPcs() {
        if (!DiscoveryClient.isWifiConnected(this)) {
            _hostsList.removeAllViews();
            TextView tv = new TextView(this);
            tv.setText("Phone is not connected to Wi-Fi. Connect to the same Wi-Fi as your PC.");
            tv.setTextColor(Color.parseColor("#B91C1C"));
            _hostsList.addView(tv);
            return;
        }
        _btnScan.setEnabled(false);
        _btnScan.setText("Scanning...");
        _hostsList.removeAllViews();
        TextView scanning = new TextView(this);
        scanning.setText("Searching local Wi-Fi for WiFiMic PCs...");
        _hostsList.addView(scanning);

        new Thread(() -> {
            List<DiscoveryClient.DiscoveredHost> hosts = DiscoveryClient.scanHosts(this, "*", Prefs.getPcIp(this), 2200, true);
            runOnUiThread(() -> {
                _btnScan.setEnabled(true);
                _btnScan.setText("Scan Wi-Fi for PCs");
                renderHosts(hosts);
            });
        }).start();
    }

    private void renderHosts(List<DiscoveryClient.DiscoveredHost> hosts) {
        _hostsList.removeAllViews();
        if (hosts.isEmpty()) {
            TextView tv = new TextView(this);
            String diag = DiscoveryClient.lastDiagnostic;
            String msg = (diag != null && !diag.isEmpty())
                    ? diag
                    : "No PCs found automatically. Ensure WiFiMic.exe is running and click 'Allow Firewall' on PC, or tap 'Enter IP'.";
            tv.setText(msg);
            tv.setTextColor(DiscoveryClient.lastBlockedByVpn ? Color.parseColor("#B91C1C") : Color.parseColor("#6B7280"));
            _hostsList.addView(tv);

            if (DiscoveryClient.lastBlockedByVpn || DiscoveryClient.isVpnActive(this)) {
                Button btnVpn = new Button(this);
                btnVpn.setText("Open VPN Settings (Enable Bypass LAN / Exclude WiFiMic)");
                btnVpn.setOnClickListener(v -> {
                    try {
                        startActivity(new Intent(Settings.ACTION_VPN_SETTINGS));
                    } catch (Exception e) {
                        startActivity(new Intent(Settings.ACTION_SETTINGS));
                    }
                });
                _hostsList.addView(btnVpn);
            }
            return;
        }
        for (DiscoveryClient.DiscoveredHost h : hosts) {
            LinearLayout row = new LinearLayout(this);
            row.setOrientation(LinearLayout.HORIZONTAL);
            row.setGravity(Gravity.CENTER_VERTICAL);
            row.setPadding(0, dp(6), 0, dp(6));

            TextView tv = new TextView(this);
            tv.setText(h.pcName + "\n" + h.ipAddress);
            tv.setTextSize(14);
            tv.setTextColor(Color.parseColor("#111827"));
            row.addView(tv, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));

            Button btnPair = new Button(this);
            btnPair.setText("Pair");
            btnPair.setOnClickListener(v -> pairWithHost(h, btnPair));
            row.addView(btnPair);
            _hostsList.addView(row);
        }
    }

    private void updateIdleSubtitle() {
        if (Prefs.isPaired(this)) return;
        String wifiIp = DiscoveryClient.getWifiIpv4(this);
        boolean vpn = DiscoveryClient.isVpnActive(this);
        String ipInfo = wifiIp != null
                ? ("Phone Wi-Fi IP: " + wifiIp + (vpn ? " (VPN active - LAN bypass enabled)" : ""))
                : "Wi-Fi not connected";
        _tvStatusTitle.setText("WiFiMic Setup");
        _tvStatusSub.setText(ipInfo + "\nGrant permissions once and pair your PC. After that, WiFiMic auto-connects on the same Wi-Fi.");
    }

    private void showManualIpDialog() {
        EditText input = new EditText(this);
        String wifiIp = DiscoveryClient.getWifiIpv4(this);
        if (wifiIp != null && wifiIp.contains(".")) {
            input.setText(wifiIp.substring(0, wifiIp.lastIndexOf('.') + 1));
            input.setSelection(input.getText().length());
        }
        input.setHint("e.g. 192.168.8.179");
        input.setInputType(InputType.TYPE_CLASS_TEXT);
        new AlertDialog.Builder(this)
                .setTitle("Enter Windows PC Wi-Fi IP")
                .setMessage("Look at the bottom of WiFiMic on your PC for its Wi-Fi IP (not VPN/VirtualBox IP).")
                .setView(input)
                .setPositiveButton("Pair", (d, w) -> {
                    String ip = input.getText().toString().trim();
                    if (ip.isEmpty()) return;
                    if (!hasMicPermission()) {
                        Toast.makeText(this, "Please grant Microphone Access first.", Toast.LENGTH_SHORT).show();
                        requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO}, REQ_MIC);
                        return;
                    }
                    _hostsList.removeAllViews();
                    TextView connecting = new TextView(this);
                    connecting.setText("Connecting to " + ip + " (check Windows PC for pairing popup)...");
                    _hostsList.addView(connecting);
                    new Thread(() -> {
                        DiscoveryClient.DiscoveredHost h = DiscoveryClient.probeDirectIp(this, ip);
                        if (h == null) {
                            h = new DiscoveryClient.DiscoveredHost("manual", ip, ip, DiscoveryClient.CONTROL_PORT, DiscoveryClient.AUDIO_PORT);
                        }
                        DiscoveryClient.DiscoveredHost target = h;
                        runOnUiThread(() -> pairWithHost(target, null));
                    }).start();
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    private void pairWithHost(DiscoveryClient.DiscoveredHost host, Button btn) {
        if (!hasMicPermission()) {
            Toast.makeText(this, "Please grant Microphone Access first.", Toast.LENGTH_SHORT).show();
            requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO}, REQ_MIC);
            return;
        }
        if (btn != null) {
            btn.setEnabled(false);
            btn.setText("Accept on PC...");
        }
        Toast.makeText(this, "Click 'Yes' on your Windows PC popup to allow pairing.", Toast.LENGTH_LONG).show();

        new Thread(() -> {
            DiscoveryClient.PairResult res = DiscoveryClient.requestPair(this, host.ipAddress, host.controlPort);
            runOnUiThread(() -> {
                if (btn != null) {
                    btn.setEnabled(true);
                    btn.setText("Pair");
                }
                if (res.ok) {
                    Prefs.savePairing(this, res.pcId, res.pcName, host.ipAddress, res.token);
                    refreshPairingUi();
                    startMicService();
                    Toast.makeText(this, "Paired with " + res.pcName + "! Auto-connect active.", Toast.LENGTH_LONG).show();
                } else {
                    AlertDialog.Builder dlg = new AlertDialog.Builder(this)
                            .setTitle("Pairing Failed")
                            .setMessage(res.message)
                            .setPositiveButton("OK", null);
                    if (DiscoveryClient.lastBlockedByVpn || DiscoveryClient.isVpnActive(this)) {
                        dlg.setNeutralButton("VPN Settings", (d, w) -> {
                            try {
                                startActivity(new Intent(Settings.ACTION_VPN_SETTINGS));
                            } catch (Exception e) {
                                startActivity(new Intent(Settings.ACTION_SETTINGS));
                            }
                        });
                    }
                    dlg.show();
                    scanForPcs();
                }
            });
        }).start();
    }

    private void startMicService() {
        Intent svc = new Intent(this, MicStreamService.class);
        startForegroundService(svc);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        refreshPermissionsUi();
        if (requestCode == REQ_MIC && grantResults.length > 0 && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            if (Prefs.isPaired(this)) startMicService();
        }
    }

    @Override
    public void onStatusChanged(String status, boolean connected, boolean muted, boolean paused) {
        runOnUiThread(() -> {
            if (Prefs.isPaired(this)) {
                _tvStatusTitle.setText(connected ? "Mic Live on PC" : "Auto-Connect Ready");
                _tvStatusSub.setText(status);
                _btnMute.setText(muted ? "Unmute Mic" : "Mute Mic");
            } else {
                updateIdleSubtitle();
            }
        });
    }
}
