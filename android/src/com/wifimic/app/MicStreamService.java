package com.wifimic.app;

import android.Manifest;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.wifi.WifiManager;
import android.os.BatteryManager;
import android.os.Build;
import android.os.IBinder;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.io.PrintWriter;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

public class MicStreamService extends Service {
    public static final String ACTION_TOGGLE_MUTE = "com.wifimic.app.ACTION_TOGGLE_MUTE";
    public static final String ACTION_TOGGLE_PAUSE = "com.wifimic.app.ACTION_TOGGLE_PAUSE";
    public static final String ACTION_RECONNECT_NOW = "com.wifimic.app.ACTION_RECONNECT_NOW";

    private static final String CHANNEL_ID = "wifimic_service";
    private static final int NOTIF_ID = 101;
    private static final int SAMPLE_RATE = 48000;
    private static final int FRAME_BYTES = 1920; // 20ms @ 48kHz mono 16-bit

    public interface StatusListener {
        void onStatusChanged(String status, boolean connected, boolean muted, boolean paused);
    }

    private static final CopyOnWriteArrayList<StatusListener> LISTENERS = new CopyOnWriteArrayList<>();
    private static volatile String currentStatus = "Idle";
    private static volatile boolean currentConnected = false;
    private static volatile boolean currentMuted = false;
    private static volatile boolean currentPaused = false;

    public static void addListener(StatusListener l) {
        if (l != null) {
            LISTENERS.addIfAbsent(l);
            l.onStatusChanged(currentStatus, currentConnected, currentMuted, currentPaused);
        }
    }

    public static void removeListener(StatusListener l) {
        LISTENERS.remove(l);
    }

    private static void publishState(String status, boolean connected, boolean muted, boolean paused) {
        currentStatus = status;
        currentConnected = connected;
        currentMuted = muted;
        currentPaused = paused;
        for (StatusListener l : LISTENERS) {
            try { l.onStatusChanged(status, connected, muted, paused); } catch (Exception ignored) {}
        }
    }

    private final Object _wakeLock = new Object();
    private volatile boolean _running = false;
    private volatile boolean _muted = false;
    private volatile boolean _pcMuted = false;
    private volatile boolean _paused = false;
    private volatile boolean _wifiAvailable = false;
    private volatile boolean _sessionActive = false;

    private Thread _workerThread;
    private ConnectivityManager _cm;
    private ConnectivityManager.NetworkCallback _netCallback;
    private WifiManager.WifiLock _wifiLock;
    private Socket _activeSocket;

    @Override
    public void onCreate() {
        super.onCreate();
        createNotificationChannel();
        _wifiAvailable = DiscoveryClient.isWifiConnected(this);
        registerWifiCallback();
        _running = true;
        _workerThread = new Thread(this::serviceLoop, "WiFiMicWorker");
        _workerThread.start();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent != null ? intent.getAction() : null;
        if (ACTION_TOGGLE_MUTE.equals(action)) {
            _muted = !_muted;
            updateNotificationAndState();
        } else if (ACTION_TOGGLE_PAUSE.equals(action)) {
            _paused = !_paused;
            Prefs.setAutoEnabled(this, !_paused);
            if (_paused) {
                closeActiveSocket();
            }
            wakeWorker();
            updateNotificationAndState();
        } else if (ACTION_RECONNECT_NOW.equals(action)) {
            _paused = false;
            Prefs.setAutoEnabled(this, true);
            closeActiveSocket();
            wakeWorker();
        }

        Notification notif = buildNotification(currentStatus);
        try {
            if (Build.VERSION.SDK_INT >= 30) {
                startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE);
            } else {
                startForeground(NOTIF_ID, notif);
            }
        } catch (Exception e) {
            // If Android 14+ denied microphone FGS start without permission, stop cleanly
            stopSelf();
            return START_NOT_STICKY;
        }
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        _running = false;
        closeActiveSocket();
        releaseWifiLock();
        unregisterWifiCallback();
        wakeWorker();
        publishState("Stopped", false, _muted, _paused);
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private void registerWifiCallback() {
        try {
            _cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            if (_cm == null) return;
            NetworkRequest req = new NetworkRequest.Builder()
                    .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .build();
            _netCallback = new ConnectivityManager.NetworkCallback() {
                @Override
                public void onAvailable(Network network) {
                    _wifiAvailable = true;
                    wakeWorker();
                }

                @Override
                public void onLost(Network network) {
                    _wifiAvailable = DiscoveryClient.isWifiConnected(MicStreamService.this);
                    if (!_wifiAvailable) {
                        closeActiveSocket();
                        wakeWorker();
                    }
                }
            };
            _cm.registerNetworkCallback(req, _netCallback);
        } catch (Exception ignored) {}
    }

    private void unregisterWifiCallback() {
        try {
            if (_cm != null && _netCallback != null) {
                _cm.unregisterNetworkCallback(_netCallback);
            }
        } catch (Exception ignored) {}
    }

    private void wakeWorker() {
        synchronized (_wakeLock) {
            _wakeLock.notifyAll();
        }
    }

    private void sleepInterruptible(long ms) {
        synchronized (_wakeLock) {
            try { _wakeLock.wait(ms); } catch (InterruptedException ignored) {}
        }
    }

    private void closeActiveSocket() {
        _sessionActive = false;
        Socket s = _activeSocket;
        if (s != null) {
            try { s.close(); } catch (Exception ignored) {}
        }
    }

    private void serviceLoop() {
        int backoffMs = 2000;
        while (_running) {
            if (!Prefs.isPaired(this)) {
                setStatus("Not paired - open app once to pair", false);
                sleepInterruptible(5000);
                continue;
            }
            if (_paused || !Prefs.isAutoEnabled(this)) {
                setStatus("Paused (tap Resume in notification)", false);
                sleepInterruptible(5000);
                continue;
            }
            if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                setStatus("Mic permission needed - open app once", false);
                sleepInterruptible(5000);
                continue;
            }
            if (!_wifiAvailable && !DiscoveryClient.isWifiConnected(this)) {
                setStatus("Waiting for Wi-Fi...", false);
                backoffMs = 2000;
                sleepInterruptible(8000);
                continue;
            }

            String targetPcId = Prefs.getPcId(this);
            String targetPcName = Prefs.getPcName(this);
            String lastIp = Prefs.getPcIp(this);
            setStatus("Looking for " + targetPcName + " on Wi-Fi...", false);

            List<DiscoveryClient.DiscoveredHost> hosts = DiscoveryClient.scanHosts(
                    this, targetPcId, lastIp, 1800, true);

            DiscoveryClient.DiscoveredHost match = null;
            for (DiscoveryClient.DiscoveredHost h : hosts) {
                if (targetPcId.equals(h.pcId)) {
                    match = h;
                    break;
                }
            }

            if (match == null) {
                setStatus("Waiting for " + targetPcName + " on same Wi-Fi...", false);
                sleepInterruptible(backoffMs);
                backoffMs = Math.min(8000, backoffMs + 1500);
                continue;
            }

            backoffMs = 2000;
            Prefs.updateLastPcIp(this, match.ipAddress);
            runAuthenticatedSession(match);
        }
    }

    private void runAuthenticatedSession(DiscoveryClient.DiscoveredHost host) {
        String phoneId = Prefs.getPhoneId(this);
        String phoneName = Prefs.getPhoneName();
        String token = Prefs.getPairToken(this);

        Socket sock = null;
        _activeSocket = null;
        Thread audioThread = null;

        try {
            sock = DiscoveryClient.createWifiBoundTcpSocket(this);
            _activeSocket = sock;
            sock.connect(new InetSocketAddress(host.ipAddress, host.controlPort), 4000);
            sock.setTcpNoDelay(true);
            sock.setSoTimeout(9000);

            PrintWriter out = new PrintWriter(new OutputStreamWriter(sock.getOutputStream(), StandardCharsets.UTF_8), true);
            BufferedReader in = new BufferedReader(new InputStreamReader(sock.getInputStream(), StandardCharsets.UTF_8));

            out.print("AUTH\t" + phoneId + "\t" + phoneName + "\t" + token + "\t" + host.audioPort + "\t" + SAMPLE_RATE + "\t1\n");
            out.flush();

            String resp = in.readLine();
            if (resp == null) return;
            if (resp.startsWith("AUTH_REVOKED")) {
                Prefs.clearPairing(this);
                setStatus("Unpaired by PC - open app to re-pair", false);
                stopSelf();
                return;
            }
            if (!resp.startsWith("AUTH_OK\t")) return;

            String[] parts = resp.split("\t");
            if (parts.length < 3) return;
            final long sessionId = Long.parseUnsignedLong(parts[1].trim(), 16);
            final int udpAudioPort = Integer.parseInt(parts[2].trim());
            final String targetIp = host.ipAddress;

            _sessionActive = true;
            acquireWifiLock();
            setStatus("Connected to " + host.pcName + " (Mic Live)", true);

            audioThread = new Thread(() -> streamAudioLoop(targetIp, udpAudioPort, sessionId), "WiFiMicAudioStream");
            audioThread.setPriority(Thread.MAX_PRIORITY);
            audioThread.start();

            sock.setSoTimeout(1000);
            long lastPing = 0;
            long lastPong = System.currentTimeMillis();
            while (_running && _sessionActive && !sock.isClosed()) {
                long now = System.currentTimeMillis();
                if (now - lastPing >= 2500) {
                    int batt = getBatteryPercent();
                    out.print("PING\t" + (_muted ? "1" : "0") + "\t" + batt + "\n");
                    out.flush();
                    lastPing = now;
                }
                if (now - lastPong > 9500) {
                    break;
                }
                try {
                    String line = in.readLine();
                    if (line == null) break;
                    lastPong = System.currentTimeMillis();
                    if (line.startsWith("UNPAIR")) {
                        Prefs.clearPairing(this);
                        stopSelf();
                        break;
                    } else if (line.startsWith("MUTE\t")) {
                        _pcMuted = line.endsWith("\t1");
                        updateNotificationAndState();
                    } else if (line.startsWith("PONG\t")) {
                        boolean newPcMute = line.endsWith("\t1");
                        if (newPcMute != _pcMuted) {
                            _pcMuted = newPcMute;
                            updateNotificationAndState();
                        }
                    }
                } catch (java.net.SocketTimeoutException ignored) {
                    // Normal read timeout tick to send periodic PING
                }
            }
        } catch (Exception ignored) {
        } finally {
            _sessionActive = false;
            _pcMuted = false;
            if (sock != null) { try { sock.close(); } catch (Exception ignored) {} }
            _activeSocket = null;
            if (audioThread != null) {
                try { audioThread.join(600); } catch (Exception ignored) {}
            }
            releaseWifiLock();
            setStatus("Disconnected - searching Wi-Fi...", false);
        }
    }

    private void streamAudioLoop(String pcIp, int udpPort, long sessionId) {
        int audioSource = Prefs.isVoiceProcessingEnabled(this)
                ? MediaRecorder.AudioSource.VOICE_COMMUNICATION
                : MediaRecorder.AudioSource.MIC;

        int minBuf = AudioRecord.getMinBufferSize(SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        int bufSize = Math.max(minBuf * 2, FRAME_BYTES * 6);

        AudioRecord recorder = null;
        DatagramSocket udp = null;
        try {
            recorder = new AudioRecord(audioSource, SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, bufSize);
            if (recorder.getState() != AudioRecord.STATE_INITIALIZED) {
                recorder.release();
                recorder = new AudioRecord(MediaRecorder.AudioSource.MIC, SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, bufSize);
            }
            if (recorder.getState() != AudioRecord.STATE_INITIALIZED) return;

            udp = DiscoveryClient.createWifiBoundDatagramSocket(this);
            InetAddress addr = InetAddress.getByName(pcIp);
            byte[] packetBuf = new byte[16 + FRAME_BYTES];
            byte[] pcmBuf = new byte[FRAME_BYTES];
            byte[] silence = new byte[FRAME_BYTES];

            // Header magic "WMIC" + 8-byte sessionId
            packetBuf[0] = 0x57;
            packetBuf[1] = 0x4D;
            packetBuf[2] = 0x49;
            packetBuf[3] = 0x43;
            for (int i = 0; i < 8; i++) {
                packetBuf[4 + i] = (byte) ((sessionId >>> (56 - i * 8)) & 0xFF);
            }

            recorder.startRecording();
            int seq = 0;

            while (_running && _sessionActive) {
                int offset = 0;
                while (offset < FRAME_BYTES && _running && _sessionActive) {
                    int n = recorder.read(pcmBuf, offset, FRAME_BYTES - offset);
                    if (n <= 0) break;
                    offset += n;
                }
                if (offset < FRAME_BYTES) break;

                packetBuf[12] = (byte) ((seq >>> 24) & 0xFF);
                packetBuf[13] = (byte) ((seq >>> 16) & 0xFF);
                packetBuf[14] = (byte) ((seq >>> 8) & 0xFF);
                packetBuf[15] = (byte) (seq & 0xFF);
                seq++;

                if (_muted || _pcMuted) {
                    System.arraycopy(silence, 0, packetBuf, 16, FRAME_BYTES);
                } else {
                    System.arraycopy(pcmBuf, 0, packetBuf, 16, FRAME_BYTES);
                }

                DatagramPacket pkt = new DatagramPacket(packetBuf, packetBuf.length, addr, udpPort);
                udp.send(pkt);
            }
        } catch (Exception ignored) {
        } finally {
            if (recorder != null) {
                try { recorder.stop(); } catch (Exception ignored) {}
                try { recorder.release(); } catch (Exception ignored) {}
            }
            if (udp != null) {
                try { udp.close(); } catch (Exception ignored) {}
            }
        }
    }

    private int getBatteryPercent() {
        try {
            Intent batt = registerReceiver(null, new IntentFilter(Intent.ACTION_BATTERY_CHANGED));
            if (batt == null) return -1;
            int level = batt.getIntExtra(BatteryManager.EXTRA_LEVEL, -1);
            int scale = batt.getIntExtra(BatteryManager.EXTRA_SCALE, -1);
            if (level >= 0 && scale > 0) return (level * 100) / scale;
        } catch (Exception ignored) {}
        return -1;
    }

    private void acquireWifiLock() {
        try {
            if (_wifiLock == null) {
                WifiManager wm = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
                if (wm != null) {
                    int mode = Build.VERSION.SDK_INT >= 29
                            ? WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                            : WifiManager.WIFI_MODE_FULL_HIGH_PERF;
                    _wifiLock = wm.createWifiLock(mode, "WiFiMic:AudioStream");
                }
            }
            if (_wifiLock != null && !_wifiLock.isHeld()) {
                _wifiLock.acquire();
            }
        } catch (Exception ignored) {}
    }

    private void releaseWifiLock() {
        try {
            if (_wifiLock != null && _wifiLock.isHeld()) {
                _wifiLock.release();
            }
        } catch (Exception ignored) {}
    }

    private void setStatus(String status, boolean connected) {
        publishState(status, connected, _muted || _pcMuted, _paused);
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        if (nm != null) {
            nm.notify(NOTIF_ID, buildNotification(status));
        }
    }

    private void updateNotificationAndState() {
        String text = currentStatus;
        if (_sessionActive) {
            text = "Connected to " + Prefs.getPcName(this)
                    + ((_muted || _pcMuted) ? " (MUTED)" : " (Mic Live)");
        }
        setStatus(text, _sessionActive);
    }

    private void createNotificationChannel() {
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        if (nm != null) {
            NotificationChannel ch = new NotificationChannel(
                    CHANNEL_ID,
                    "WiFiMic Background Service",
                    NotificationManager.IMPORTANCE_LOW);
            ch.setShowBadge(false);
            nm.createNotificationChannel(ch);
        }
    }

    private Notification buildNotification(String text) {
        Intent openIntent = new Intent(this, MainActivity.class);
        PendingIntent contentPi = PendingIntent.getActivity(
                this, 0, openIntent, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);

        Intent muteIntent = new Intent(this, MicStreamService.class).setAction(ACTION_TOGGLE_MUTE);
        PendingIntent mutePi = PendingIntent.getService(
                this, 1, muteIntent, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);

        Intent pauseIntent = new Intent(this, MicStreamService.class).setAction(ACTION_TOGGLE_PAUSE);
        PendingIntent pausePi = PendingIntent.getService(
                this, 2, pauseIntent, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);

        return new Notification.Builder(this, CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_mic_notif)
                .setContentTitle("WiFiMic")
                .setContentText(text)
                .setOngoing(true)
                .setContentIntent(contentPi)
                .addAction(new Notification.Action.Builder(
                        null, (_muted ? "Unmute" : "Mute"), mutePi).build())
                .addAction(new Notification.Action.Builder(
                        null, (_paused ? "Resume" : "Pause"), pausePi).build())
                .build();
    }
}
