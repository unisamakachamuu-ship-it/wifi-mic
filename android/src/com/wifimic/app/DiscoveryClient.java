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
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

public final class DiscoveryClient {
    public static final int DISCOVERY_PORT = 48520;
    public static final int CONTROL_PORT = 48521;
    public static final int AUDIO_PORT = 48522;

    public static volatile String lastDiagnostic = "";
    public static volatile boolean lastBlockedByVpn = false;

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

    /**
     * Returns the underlying physical Wi-Fi Network (never a VPN tunnel),
     * so sockets bound to it bypass any active VPN when the VPN permits LAN bypass.
     */
    public static Network getWifiNetwork(Context ctx) {
        ConnectivityManager cm = (ConnectivityManager) ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return null;

        Network fallback = null;
        for (Network net : cm.getAllNetworks()) {
            NetworkCapabilities caps = cm.getNetworkCapabilities(net);
            if (caps == null) continue;
            if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                    && !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) {
                if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) {
                    return net;
                }
                fallback = net;
            }
        }
        return fallback;
    }

    public static boolean isVpnActive(Context ctx) {
        ConnectivityManager cm = (ConnectivityManager) ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        for (Network net : cm.getAllNetworks()) {
            NetworkCapabilities caps = cm.getNetworkCapabilities(net);
            if (caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) {
                return true;
            }
        }
        return false;
    }

    public static boolean isWifiConnected(Context ctx) {
        return getWifiNetwork(ctx) != null;
    }

    public static String getWifiIpv4(Context ctx) {
        ConnectivityManager cm = (ConnectivityManager) ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return null;
        Network wifi = getWifiNetwork(ctx);
        if (wifi != null) {
            LinkProperties lp = cm.getLinkProperties(wifi);
            if (lp != null) {
                for (LinkAddress la : lp.getLinkAddresses()) {
                    if (la.getAddress() instanceof Inet4Address) {
                        return la.getAddress().getHostAddress();
                    }
                }
            }
        }
        return null;
    }

    public static DatagramSocket createWifiBoundDatagramSocket(Context ctx) throws Exception {
        DatagramSocket sock = new DatagramSocket();
        Network wifi = getWifiNetwork(ctx);
        if (wifi != null) {
            try {
                wifi.bindSocket(sock);
                lastBlockedByVpn = false;
            } catch (Exception e) {
                String msg = e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName();
                if (msg.contains("EPERM") || msg.contains("Operation not permitted")) {
                    lastBlockedByVpn = true;
                }
                lastDiagnostic = "UDP bindSocket error: " + msg;
            }
        }
        return sock;
    }

    /**
     * Connects a TCP socket to (ip, port), trying Wi-Fi Network binding first (bypassing VPN),
     * and falling back to an unbound socket if bindSocket fails (in case VPN excludes LAN routes).
     */
    public static Socket connectTcp(Context ctx, String ip, int port, int connectTimeoutMs, int soTimeoutMs) throws Exception {
        Network wifi = getWifiNetwork(ctx);
        Exception firstErr = null;

        if (wifi != null) {
            Socket boundSock = null;
            try {
                boundSock = new Socket();
                wifi.bindSocket(boundSock);
                boundSock.connect(new InetSocketAddress(ip, port), connectTimeoutMs);
                boundSock.setSoTimeout(soTimeoutMs);
                lastBlockedByVpn = false;
                return boundSock;
            } catch (Exception e) {
                firstErr = e;
                String msg = e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName();
                if (msg.contains("EPERM") || msg.contains("Operation not permitted")) {
                    lastBlockedByVpn = true;
                }
                try { if (boundSock != null) boundSock.close(); } catch (Exception ignored) {}
            }
        }

        // Fallback: unbound socket (works when VPN excludes private LAN subnets in routing table)
        Socket plainSock = new Socket();
        try {
            plainSock.connect(new InetSocketAddress(ip, port), connectTimeoutMs);
            plainSock.setSoTimeout(soTimeoutMs);
            return plainSock;
        } catch (Exception secondErr) {
            try { plainSock.close(); } catch (Exception ignored) {}
            if (firstErr != null) {
                throw new Exception("Wi-Fi bound: " + firstErr.getMessage() + " | Fallback: " + secondErr.getMessage());
            }
            throw secondErr;
        }
    }

    public static List<DiscoveredHost> scanHosts(Context ctx, String targetPcId, String preferredIp, int timeoutMs, boolean subnetScanIfEmpty) {
        Map<String, DiscoveredHost> found = Collections.synchronizedMap(new LinkedHashMap<String, DiscoveredHost>());
        lastDiagnostic = "";
        lastBlockedByVpn = false;

        String phoneId = Prefs.getPhoneId(ctx);
        String phoneName = Prefs.getPhoneName();
        String probe = "WMIC_PROBE\tv1\t" + phoneId + "\t" + phoneName + "\t" + (targetPcId == null || targetPcId.isEmpty() ? "*" : targetPcId);
        byte[] probeBytes = probe.getBytes(StandardCharsets.UTF_8);

        // 1. Fast direct TCP INFO check on preferredIp if known
        if (preferredIp != null && !preferredIp.isEmpty()) {
            DiscoveredHost direct = queryTcpInfo(ctx, preferredIp, CONTROL_PORT, 900);
            if (direct != null) {
                found.put(direct.pcId, direct);
                if (targetPcId != null && targetPcId.equals(direct.pcId)) {
                    lastDiagnostic = "Connected to " + direct.pcName + " via TCP";
                    return new ArrayList<>(found.values());
                }
            }
        }

        String localIp = getWifiIpv4(ctx);

        // 2. UDP probe (subnet broadcast + 255.255.255.255 + subnet UDP sweep)
        try (DatagramSocket sock = createWifiBoundDatagramSocket(ctx)) {
            sock.setBroadcast(true);
            sock.setSoTimeout(250);

            if (preferredIp != null && !preferredIp.isEmpty()) {
                try {
                    sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName(preferredIp), DISCOVERY_PORT));
                } catch (Exception ignored) {}
            }

            if (localIp != null) {
                int lastDot = localIp.lastIndexOf('.');
                if (lastDot > 0) {
                    String bcast = localIp.substring(0, lastDot) + ".255";
                    try {
                        sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName(bcast), DISCOVERY_PORT));
                    } catch (Exception ignored) {}
                }
            }

            try {
                sock.send(new DatagramPacket(probeBytes, probeBytes.length, InetAddress.getByName("255.255.255.255"), DISCOVERY_PORT));
            } catch (Exception ignored) {}

            long deadline = System.currentTimeMillis() + Math.min(timeoutMs, 1400);
            byte[] buf = new byte[1024];
            boolean didUdpSubnet = false;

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
                    if (subnetScanIfEmpty && found.isEmpty() && !didUdpSubnet && localIp != null) {
                        didUdpSubnet = true;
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
        } catch (Exception e) {
            if (lastDiagnostic.isEmpty()) lastDiagnostic = "UDP error: " + e.getMessage();
        }

        // 3. Parallel TCP port 48521 scan fallback (works even if router drops all UDP)
        if (found.isEmpty() && subnetScanIfEmpty && localIp != null) {
            int lastDot = localIp.lastIndexOf('.');
            if (lastDot > 0) {
                String prefix = localIp.substring(0, lastDot + 1);
                ExecutorService pool = Executors.newFixedThreadPool(32);
                for (int i = 1; i <= 254; i++) {
                    final String candidateIp = prefix + i;
                    if (candidateIp.equals(localIp)) continue;
                    pool.submit(() -> {
                        if (targetPcId != null && !targetPcId.equals("*") && found.containsKey(targetPcId)) return;
                        DiscoveredHost h = queryTcpInfo(ctx, candidateIp, CONTROL_PORT, 350);
                        if (h != null) {
                            found.put(h.pcId, h);
                        }
                    });
                }
                pool.shutdown();
                try { pool.awaitTermination(3200, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
            }
        }

        if (found.isEmpty()) {
            if (lastBlockedByVpn || (isVpnActive(ctx) && lastDiagnostic.contains("EPERM"))) {
                lastDiagnostic = "Active VPN is blocking local LAN access (EPERM). Enable 'Bypass LAN' or exclude WiFiMic in your VPN app.";
            } else if (lastDiagnostic.isEmpty()) {
                lastDiagnostic = "Scanned " + (localIp != null ? localIp : "Wi-Fi") + " (UDP 48520 & TCP 48521): no WiFiMic PC answered.";
            }
        } else {
            lastDiagnostic = "Found " + found.size() + " PC(s) on Wi-Fi";
        }

        return new ArrayList<>(found.values());
    }

    public static DiscoveredHost queryTcpInfo(Context ctx, String ip, int controlPort, int timeoutMs) {
        if (ip == null || ip.trim().isEmpty()) return null;
        String cleanIp = ip.trim();
        try (Socket sock = connectTcp(ctx, cleanIp, controlPort, timeoutMs, timeoutMs)) {
            PrintWriter out = new PrintWriter(new OutputStreamWriter(sock.getOutputStream(), StandardCharsets.UTF_8), true);
            BufferedReader in = new BufferedReader(new InputStreamReader(sock.getInputStream(), StandardCharsets.UTF_8));
            out.print("INFO\n");
            out.flush();
            String resp = in.readLine();
            return parseHostBeacon(resp, cleanIp);
        } catch (Exception e) {
            String msg = e.getMessage() != null ? e.getMessage() : "";
            if (msg.contains("EPERM") || msg.contains("Operation not permitted")) {
                lastBlockedByVpn = true;
                lastDiagnostic = "TCP probe blocked by VPN (EPERM)";
            }
            return null;
        }
    }

    public static DiscoveredHost probeDirectIp(Context ctx, String ip) {
        if (ip == null || ip.trim().isEmpty()) return null;
        String cleanIp = ip.trim();
        DiscoveredHost tcpHost = queryTcpInfo(ctx, cleanIp, CONTROL_PORT, 2000);
        if (tcpHost != null) return tcpHost;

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
        try (Socket sock = connectTcp(ctx, pcIp, controlPort, 5000, 45000)) {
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
            String err = e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName();
            String hint = (lastBlockedByVpn || err.contains("EPERM"))
                    ? "\n\nYour phone's VPN is blocking local LAN access. Turn on 'Bypass LAN' in your VPN app or exclude WiFiMic in Split Tunneling."
                    : "\n\nVerify:\n1. Both phone & PC are on the same Wi-Fi\n2. You typed the PC's Wi-Fi IP shown at the bottom of WiFiMic.exe\n3. You clicked 'Allow Firewall' on PC";
            return new PairResult(false, "Cannot reach " + pcIp + ":" + controlPort + "\n(" + err + ")" + hint, null, null, null);
        }
    }
}
