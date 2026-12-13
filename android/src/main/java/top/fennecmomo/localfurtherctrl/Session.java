package top.fennecmomo.localfurtherctrl;

import android.media.*;
import android.net.Network;
import android.os.SystemClock;
import java.io.*;
import java.net.*;
import java.nio.*;
import java.util.Set;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicBoolean;
import javax.net.ssl.*;

final class Session {
    static final int MOVE=5, DOWN=6, UP=7, WHEEL=8, KEY_DOWN=9, KEY_UP=10, RELEASE=11, TEXT=21;
    static final int CURSOR_QUERY=22;
    private static final int START=1, PING=2, PONG=3, PRESENTED=4, USE_DESKTOP=12, INPUT_STATE=18, DESKTOP_PAUSED=20,
            CURSOR_REPLY=23, VOICE_INFO=24;
    interface Listener {
        void status(String text);
        void paused(boolean paused);
        void sound(boolean available);
        void cursor(int request,boolean text);
        void microphone(int route,boolean enabled,String problem);
        void ended(String reason);
    }

    private final Discovery discovery;
    final Discovery.Peer peer;
    final RemoteView screen;
    private final Listener listener;
    private final boolean balanced, sound;
    private final Set<Socket> sockets = ConcurrentHashMap.newKeySet();
    private final AtomicBoolean stopped = new AtomicBoolean();
    private final ArrayBlockingQueue<byte[]> messages = new ArrayBlockingQueue<>(512);
    private final ScheduledExecutorService tasks = Executors.newScheduledThreadPool(5);
    private Network network;
    private SSLSocketFactory factory;
    private volatile int ping;
    private volatile boolean muted, paused, ready;
    private SSLSocket audio;
    private volatile Microphone mic;
    private volatile int voiceRoute, errors;

    Session(Discovery discovery, Discovery.Peer peer, RemoteView screen, boolean balanced, boolean sound, Listener listener) {
        this.discovery = discovery;
        this.peer = peer;
        this.screen = screen;
        this.balanced = balanced;
        this.sound = sound;
        this.listener = listener;
    }

    void start() { tasks.execute(() -> {
        try {
            network = discovery.announce(peer);
            factory = discovery.identity().factory(peer.fingerprint);
            SSLSocket main = connect();
            DataInputStream input = new DataInputStream(main.getInputStream());
            OutputStream output = main.getOutputStream();
            output.write(new byte[]{'L','F','C','6',(byte)(sound ? 1 : 0)});
            boolean withSound = input.readUnsignedByte() == 1;
            SSLSocket video = join(input);
            SSLSocket exchange = join(input);
            if (withSound) audio = join(input);
            exchange.getOutputStream().write(0); // no automatic phone clipboard or file sharing
            new DataInputStream(exchange.getInputStream()).readUnsignedByte();
            video.setSoTimeout(0); // idle desktops may have no frames for minutes
            main.setSoTimeout(6000);
            if (audio != null) audio.setSoTimeout(0);
            listener.sound(withSound);
            output.write(message(START, balanced ? 1 : 0, 1, 1));
            mic=new Microphone(video.getOutputStream(),problem->listener.microphone(voiceRoute,false,problem));
            post(VOICE_INFO,0,0,0);
            tasks.execute(() -> write(output));
            tasks.scheduleAtFixedRate(() -> post(PING, (int)SystemClock.elapsedRealtime(),0,0), 0,1,TimeUnit.SECONDS);
            tasks.execute(() -> frames(video));
            if (withSound) tasks.execute(this::playAudio);
            byte[] data = new byte[16];
            ByteBuffer reply = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
            while (!stopped.get()) {
                input.readFully(data);
                int op = reply.getInt(0), a = reply.getInt(4);
                if (op == PONG) ping = (int)SystemClock.elapsedRealtime() - a;
                if (op == DESKTOP_PAUSED) { paused = a != 0; if (paused) microphone(false); listener.paused(paused); }
                if (op == CURSOR_REPLY && !paused) listener.cursor(a,reply.getInt(8)==1);
                if (op == VOICE_INFO) {
                    int failed=reply.getInt(8);
                    boolean error=failed!=errors;
                    if (error || a!=voiceRoute) mic.set(false);
                    voiceRoute=a;
                    errors=failed;
                    listener.microphone(a,mic.enabled(),error?"电脑接收语音失败，请检查输出设备":"");
                }
                if (op == INPUT_STATE && a != 0) listener.status("电脑未接收输入，请检查权限");
            }
        } catch (Exception e) {
            if (!stopped.get()) finish(e instanceof SSLHandshakeException ? "无法验证设备，请刷新后重试"
                    : ready ? "连接已结束" : "连接失败，请确认电脑允许接入并使用新版程序");
        }
    }); }

    private SSLSocket connect() throws IOException {
        Socket tcp = new Socket();
        sockets.add(tcp);
        if (stopped.get()) { tcp.close(); throw new EOFException(); }
        network.bindSocket(tcp);
        tcp.setTcpNoDelay(true);
        String host = peer.address.getHostAddress();
        tcp.connect(new InetSocketAddress(peer.address, Discovery.PORT), 4500);
        SSLSocket tls = (SSLSocket)factory.createSocket(tcp, host, Discovery.PORT, true);
        tls.setSoTimeout(6000);
        tls.startHandshake();
        return tls;
    }

    private SSLSocket join(DataInputStream control) throws IOException {
        byte[] ticket = new byte[32];
        control.readFully(ticket);
        SSLSocket stream = connect();
        stream.getOutputStream().write(ticket);
        if (new DataInputStream(stream.getInputStream()).readInt() != 0x4c464331) throw new IOException();
        return stream;
    }

    private void frames(SSLSocket video) {
        try (Picture decoder = new Picture(screen)) {
            DataInputStream input = new DataInputStream(new BufferedInputStream(video.getInputStream(), 65536));
            int id = 0;
            long next = 0;
            while (!stopped.get()) {
                if (!decoder.receive(input)) { post(USE_DESKTOP,0,0,0); continue; }
                ready = true;
                post(PRESENTED,++id,0,0);
                if (SystemClock.elapsedRealtime() >= next) {
                    listener.status(decoder.mode() + "   ·   " + ping + " ms");
                    next = SystemClock.elapsedRealtime() + 900;
                }
            }
        } catch (Exception e) { finish("画面传输已结束"); }
    }

    private void write(OutputStream out) {
        try {
            while (!stopped.get()) out.write(messages.take());
        } catch (Exception e) { finish("控制连接已结束"); }
    }
    private static byte[] message(int op,int a,int b,int c) {
        return ByteBuffer.allocate(16).order(ByteOrder.LITTLE_ENDIAN).putInt(op).putInt(a).putInt(b).putInt(c).array();
    }
    private void post(int op,int a,int b,int c) {
        if (!stopped.get() && !messages.offer(message(op,a,b,c))) finish("网络拥堵，请重新连接");
    }
    void send(int op,int a,int b,int c) {
        if (ready && !paused) post(op,a,b,c);
    }
    void release() { send(RELEASE,0,0,0); }
    void key(int code) {
        send(KEY_DOWN,code,0,0);
        send(KEY_UP,code,0,0);
    }
    void text(String value) {
        if (!ready || paused || stopped.get()) return;
        // Batch committed text to keep large IME commits from flooding the control queue.
        ByteArrayOutputStream out=new ByteArrayOutputStream();
        value.codePoints().forEach(cp -> {
            if (cp=='\n' || cp=='\t') {
                int key=cp=='\n'?13:9;
                out.write(message(KEY_DOWN,key,0,0),0,16); out.write(message(KEY_UP,key,0,0),0,16);
            } else if (cp>31) out.write(message(TEXT,cp,0,0),0,16);
        });
        if (out.size()>0 && !messages.offer(out.toByteArray())) finish("网络拥堵，请重新连接");
    }
    void microphone(boolean enabled) {
        Microphone current=mic;
        if (current==null || (enabled && (stopped.get() || !ready || paused || voiceRoute==0))) return;
        current.set(enabled);
        listener.microphone(voiceRoute,current.enabled(),"");
    }

    boolean toggleSound() {
        muted = !muted;
        boolean off = muted;
        if (!stopped.get() && audio != null) tasks.execute(() -> {
            try { audio.getOutputStream().write(off ? 0 : 1); } catch (IOException ignored) { }
        });
        return off;
    }

    private void playAudio() {
        AudioTrack track = null;
        int rate = 0;
        try {
            DataInputStream input = new DataInputStream(new BufferedInputStream(audio.getInputStream(),16384));
            byte[] block = new byte[76800];
            while (!stopped.get()) {
                int hz = Integer.reverseBytes(input.readInt()), size = Integer.reverseBytes(input.readInt());
                if (hz == 0 && size == 0) continue;
                if (hz < 8000 || hz > 192000 || size <= 0 || size > hz/10*4 || size%4 != 0) throw new IOException();
                input.readFully(block,0,size);
                if (muted) continue;
                if (rate != hz) {
                    if (track != null) track.release();
                    int min = AudioTrack.getMinBufferSize(hz, AudioFormat.CHANNEL_OUT_STEREO,AudioFormat.ENCODING_PCM_16BIT);
                    track = new AudioTrack.Builder().setAudioAttributes(new AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_MEDIA).build())
                            .setAudioFormat(new AudioFormat.Builder().setSampleRate(hz)
                            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
                            .setBufferSizeInBytes(Math.max(min, hz/25*4)).setTransferMode(AudioTrack.MODE_STREAM).build();
                    track.play();
                    rate = hz;
                }
                if (track.write(block,0,size) < 0) throw new IOException();
            }
        } catch (Exception e) {
            if (!stopped.get()) {
                listener.sound(false);
                try { audio.getOutputStream().write(0); } catch (IOException ignored) { }
            }
        } finally { if (track != null) track.release(); }
    }

    void finish(String reason) {
        if (!stopped.compareAndSet(false,true)) return;
        if (mic!=null) mic.close();
        tasks.shutdownNow();
        new Thread(() -> {
            for (Socket s : sockets) try { s.close(); } catch (IOException ignored) { }
        }, "LFC close").start();
        listener.ended(reason);
    }
}
