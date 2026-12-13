package top.fennecmomo.localfurtherctrl;

import android.content.Context;
import android.net.*;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.SystemClock;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;

final class Discovery implements Closeable {
    static final int PORT = 47182;
    interface Listener { void devices(String network, List<Peer> peers); }
    static final class Peer {
        final InetAddress address;
        final String name, fingerprint;
        final int state;
        final long seen = SystemClock.elapsedRealtime();
        Peer(InetAddress address, String[] parts) {
            this.address = address;
            name = parts[4];
            fingerprint = parts[3];
            state = parts[2].charAt(0) - '0';
        }
    }

    private final ConnectivityManager manager;
    private final WifiManager.MulticastLock lock;
    private final Listener listener;
    private final ScheduledExecutorService worker = Executors.newSingleThreadScheduledExecutor();
    private final Map<InetAddress,Peer> peers = new ConcurrentHashMap<>();
    private volatile DatagramSocket socket;
    private volatile Network network;
    private volatile boolean closed, busy;
    private volatile Identity identity;
    private InetAddress local, broadcast;
    private int mask;

    Discovery(Context context, Listener listener) {
        this.listener = listener;
        manager = context.getSystemService(ConnectivityManager.class);
        WifiManager wifi = context.getApplicationContext().getSystemService(WifiManager.class);
        lock = wifi == null ? null : wifi.createMulticastLock("LocalFurtherCtrl");
        if (lock != null) lock.acquire();
        worker.scheduleWithFixedDelay(this::refresh, 0, 2500, TimeUnit.MILLISECONDS);
    }

    private static int number(InetAddress ip) { return java.nio.ByteBuffer.wrap(ip.getAddress()).getInt(); }

    private static boolean privateAddress(InetAddress ip) {
        return ip instanceof Inet4Address && (ip.isSiteLocalAddress() || ip.isLinkLocalAddress());
    }

    private Network route() throws IOException {
        for (Network n : manager.getAllNetworks()) {
            NetworkCapabilities c = manager.getNetworkCapabilities(n);
            LinkProperties p = manager.getLinkProperties(n);
            if (p == null || c == null || !c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    !c.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) continue;
            for (LinkAddress link : p.getLinkAddresses()) {
                InetAddress ip = link.getAddress();
                if (!privateAddress(ip) || link.getPrefixLength() < 1 || link.getPrefixLength() > 30) continue;
                mask = -1 << (32 - link.getPrefixLength());
                local = ip;
                broadcast = InetAddress.getByAddress(java.nio.ByteBuffer.allocate(4).putInt(number(ip) | ~mask).array());
                return n;
            }
        }
        return null;
    }

    void scan() {
        if (!closed) worker.execute(this::refresh);
    }

    private synchronized void refresh() {
        if (closed) return;
        try {
            if (identity == null) identity = new Identity();
            InetAddress before = local;
            Network next = route();
            if (next == null || !next.equals(network) || !local.equals(before) || socket == null || socket.isClosed()) {
                reset();
                if (next == null) { listener.devices("请连接 Wi-Fi", Collections.emptyList()); return; }
                network = next;
                DatagramSocket receiver = new DatagramSocket(null);
                socket = receiver;
                receiver.setReuseAddress(true);
                receiver.setBroadcast(true);
                next.bindSocket(receiver);
                receiver.bind(new InetSocketAddress(PORT));
                new Thread(() -> receive(receiver), "LFC discovery").start();
            }
            peers.values().removeIf(p -> SystemClock.elapsedRealtime() - p.seen > 10000);
            send(broadcast, true, busy ? 1 : 2);
            publish();
        } catch (Exception ex) {
            reset();
            listener.devices(identity == null ? "设备身份初始化失败" : "无法发现设备，请检查 Wi-Fi 权限", Collections.emptyList());
        }
    }

    private void reset() {
        if (socket != null) socket.close();
        socket = null;
        network = null;
        peers.clear();
    }

    private void publish() {
        ArrayList<Peer> list = new ArrayList<>(peers.values());
        list.sort(Comparator.comparingInt((Peer p) -> p.state).thenComparing(p -> p.name));
        listener.devices("Wi-Fi   " + local.getHostAddress(), list);
    }

    private void receive(DatagramSocket receiver) {
        byte[] bytes = new byte[513];
        try {
            while (!receiver.isClosed()) {
                DatagramPacket packet = new DatagramPacket(bytes, bytes.length);
                receiver.receive(packet);
                InetAddress from = packet.getAddress();
                if (packet.getLength() > 512 || !privateAddress(from)) continue;
                String[] fields = new String(bytes, 0, packet.getLength(), StandardCharsets.UTF_8).split("\\|", -1);
                if (fields.length != 5 || !"LFC6".equals(fields[0]) || !fields[1].matches("[01]") ||
                        !fields[2].matches("[0-3]") || !fields[3].matches("[A-Fa-f0-9]{64}") ||
                        !fields[4].matches("[^\\p{Cntrl}]{1,64}")) continue;
                synchronized (this) {
                    if (closed || receiver != socket || from.equals(local) || identity.fingerprint.equals(fields[3])
                            || ((number(from) ^ number(local)) & mask) != 0) continue;
                    Peer peer = new Peer(from, fields);
                    Peer old = peers.get(from);
                    if (peer.state == 3) {
                        if (old != null && old.fingerprint.equals(peer.fingerprint)) peers.remove(from);
                    } else {
                        peers.put(from, peer);
                        if (fields[1].equals("1") || old == null) send(from, false, busy ? 1 : 2);
                    }
                    publish();
                }
            }
        } catch (IOException ignored) { receiver.close(); }
    }

    private void send(InetAddress address, boolean query, int state) throws IOException {
        String model = Build.MODEL.replaceAll("[|\\p{Cntrl}]", " ");
        if (model.length() > 48) model = model.substring(0,48);
        byte[] msg = ("LFC6|" + (query ? 1 : 0) + "|" + state + "|" + identity.fingerprint + "|Android · " + model)
                .getBytes(StandardCharsets.UTF_8);
        socket.send(new DatagramPacket(msg, msg.length, address, PORT));
    }

    synchronized Network announce(Peer peer) throws IOException {
        Peer current = peers.get(peer.address);
        if (closed || network == null || current == null || current.state != 0 ||
                !peer.fingerprint.equals(current.fingerprint)) throw new IOException("设备已离线或正在使用");
        busy = true;
        send(peer.address, false, 1);
        return network;
    }
    Identity identity() { return identity; }
    void idle() { busy = false; scan(); }

    public synchronized void close() {
        if (closed) return;
        closed = true;
        worker.shutdownNow();
        reset();
        if (lock != null && lock.isHeld()) lock.release();
    }
}
