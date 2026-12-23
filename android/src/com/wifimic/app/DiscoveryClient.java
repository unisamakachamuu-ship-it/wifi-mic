package com.wifimic.app;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.io.PrintWriter;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

public final class DiscoveryClient {
    public static final int DISCOVERY_PORT = 48520;
    public static final int CONTROL_PORT = 48521;
    public static final int AUDIO_PORT = 48522;

    public static final class DiscoveredHost {
        public final String pcId;
        public final String pcName;
        public final String ipAddress;
        public final int controlPort;
        public final int audioPort;

        public DiscoveredHost(String pcId, String pcName, String ipAddress, int controlPort, int audioPort) {
            this.pcId = pcId;
            this.pcName = pcName;
            this.ipAddress = ipAddress;
            this.controlPort = controlPort;
            this.audioPort = audioPort;
        }
    }

    public static final class PairResult {
        public final boolean ok;
        public final String message;
        public final String pcId;
        public final String pcName;
        public final String token;

        public PairResult(boolean ok, String message, String pcId, String pcName, String token) {
            this.ok = ok;
            this.message = message;
            this.pcId = pcId;
            this.pcName = pcName;
            this.token = token;
        }
    }

    private DiscoveryClient() {}

    public static boolean isWifiConnected(Context ctx) {
        ConnectivityManager cm = (ConnectivityManager) ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        Network active = cm.getActiveNetwork();
        if (active == null) return false;
        NetworkCapabilities caps = cm.getNetworkCapabilities(active);
        return caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI);
    }

    public static String getWifiIpv4(Context ctx) {
        ConnectivityManager cm = (ConnectivityManager) ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return null;
        for (Network net : cm.getAllNetworks()) {
            NetworkCapabilities caps = cm.getNetworkCapabilities(net);
            if (caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                LinkProperties lp = cm.getLinkProperties(net);
                if (lp != null) {
                    for (LinkAddress la : lp.getLinkAddresses()) {
                        if (la.getAddress() instanceof Inet4Address) {
                            return la.getAddress().getHostAddress();
                        }
                    }
                }
            }
        }
        return null;
    }

    public static List<DiscoveredHost> scanHosts(Context ctx, String targetPcId, String preferredIp, int timeoutMs, boolean subnetScanIfEmpty) {
        Map<String, DiscoveredHost> found = new LinkedHashMap<>();
        String phoneId = Prefs.getPhoneId(ctx);
        String phoneName = Prefs.getPhoneName();
        String probe = "WMIC_PROBE\tv1\t" + phoneId + "\t" + phoneName + "\t" + (targetPcId == null || targetPcId.isEmpty() ? "*" : targetPcId);
        byte[] probeBytes = probe.getBytes(StandardCharsets.UTF_8);

        try (DatagramSocket sock = new DatagramSocket()) {
            sock.setBroadcast(true);
            sock.setSoTimeout(350);

            if (preferredIp != null && !preferredIp.isEmpty()) {
                try {
                    sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName(preferredIp), DISCOVERY_PORT));
                } catch (Exception ignored) {}
            }

            try {
                sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName("255.255.255.255"), DISCOVERY_PORT));
            } catch (Exception ignored) {}

            String localIp = getWifiIpv4(ctx);
            if (localIp != null) {
                int lastDot = localIp.lastIndexOf('.');
                if (lastDot > 0) {
                    String bcast = localIp.substring(0, lastDot) + ".255";
                    try {
                        sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName(bcast), DISCOVERY_PORT));
                    } catch (Exception ignored) {}
                }
            }

            long deadline = System.currentTimeMillis() + timeoutMs;
            byte[] buf = new byte[1024];
            boolean didSubnetScan = false;

            while (System.currentTimeMillis() < deadline) {
                try {
                    DatagramPacket pkt = new DatagramPacket(buf, buf.length);
                    sock.receive(pkt);
                    String text = new String(pkt.getData(), 0, pkt.getLength(), StandardCharsets.UTF_8);
                    DiscoveredHost host = parseHostBeacon(text, pkt.getAddress().getHostAddress());
                    if (host != null) {
                        found.put(host.pcId, host);
                        if (targetPcId != null && targetPcId.equals(host.pcId)) {
                            break;
                        }
                    }
                } catch (Exception timeoutEx) {
                    if (subnetScanIfEmpty && found.isEmpty() && !didSubnetScan && localIp != null) {
                        didSubnetScan = true;
                        int lastDot = localIp.lastIndexOf('.');
                        if (lastDot > 0) {
                            String prefix = localIp.substring(0, lastDot + 1);
                            for (int i = 1; i <= 254; i++) {
                                String ip = prefix + i;
                                if (ip.equals(localIp)) continue;
                                try {
                                    sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName(ip), DISCOVERY_PORT));
                                } catch (Exception ignored) {}
                            }
                        }
                    }
                }
            }
        } catch (Exception ignored) {}

        return new ArrayList<>(found.values());
    }

    public static DiscoveredHost probeDirectIp(Context ctx, String ip) {
        if (ip == null || ip.trim().isEmpty()) return null;
        String cleanIp = ip.trim();
        List<DiscoveredHost> hosts = scanHosts(ctx, "*", cleanIp, 1200, false);
        for (DiscoveredHost h : hosts) {
            if (cleanIp.equals(h.ipAddress)) return h;
        }
        return hosts.isEmpty() ? null : hosts.get(0);
    }

    private static DiscoveredHost parseHostBeacon(String msg, String senderIp) {
        if (msg == null || !msg.startsWith("WMIC_HOST\t")) return null;
        String[] parts = msg.split("\t");
        if (parts.length < 6) return null;
        try {
            String pcId = parts[2].trim();
            String pcName = parts[3].trim();
            int ctrlPort = Integer.parseInt(parts[4].trim());
            int audPort = Integer.parseInt(parts[5].trim());
            if (pcId.isEmpty()) return null;
            return new DiscoveredHost(pcId, pcName, senderIp, ctrlPort, audPort);
        } catch (Exception e) {
            return null;
        }
    }

    public static PairResult requestPair(Context ctx, String pcIp, int controlPort) {
        String phoneId = Prefs.getPhoneId(ctx);
        String phoneName = Prefs.getPhoneName();
        try (Socket sock = new Socket()) {
            sock.connect(new InetSocketAddress(pcIp, controlPort), 4000);
            sock.setSoTimeout(35000);
            PrintWriter out = new PrintWriter(new OutputStreamWriter(sock.getOutputStream(), StandardCharsets.UTF_8), true);
            BufferedReader in = new BufferedReader(new InputStreamReader(sock.getInputStream(), StandardCharsets.UTF_8));

            out.print("PAIR_REQ\t" + phoneId + "\t" + phoneName + "\n");
            out.flush();

            String resp = in.readLine();
            if (resp == null) {
                return new PairResult(false, "PC closed connection before responding.", null, null, null);
            }
            if (resp.startsWith("PAIR_OK\t")) {
                String[] parts = resp.split("\t");
                if (parts.length >= 4) {
                    return new PairResult(true, "Paired!", parts[1].trim(), parts[2].trim(), parts[3].trim());
                }
            }
            if (resp.startsWith("PAIR_DENY")) {
                return new PairResult(false, "Pairing was declined on PC.", null, null, null);
            }
            return new PairResult(false, "Unexpected response: " + resp, null, null, null);
        } catch (Exception e) {
            return new PairResult(false, "Cannot reach PC: " + e.getMessage(), null, null, null);
        }
    }
}
