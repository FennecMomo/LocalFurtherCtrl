package top.fennecmomo.localfurtherctrl;

import android.content.Context;
import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.concurrent.*;
import livekit.org.webrtc.*;
import livekit.org.webrtc.PeerConnection.*;

// WebRTC owns callback buffers. Copy them before returning and let the
// existing update worker be the sole owner of the file and native objects.
final class SharePeer implements AutoCloseable, PeerConnection.Observer, DataChannel.Observer {
    private static final byte[] END=new byte[0], FAILED=new byte[0];
    private static boolean initialized;
    private final BlockingQueue<byte[]> inbox=new ArrayBlockingQueue<>(128);
    private final CountDownLatch gathered=new CountDownLatch(1);
    private PeerConnectionFactory factory;
    private PeerConnection pc;
    private DataChannel channel;
    private volatile boolean stopped;

    private static synchronized void initialize(Context context) {
        if (initialized) return;
        PeerConnectionFactory.initialize(PeerConnectionFactory.InitializationOptions
                .builder(context).createInitializationOptions());
        initialized=true;
    }

    private static final class Description implements SdpObserver {
        private final CompletableFuture<SessionDescription> result=new CompletableFuture<>();
        @Override public void onCreateSuccess(SessionDescription s) { result.complete(s); }
        @Override public void onSetSuccess() { result.complete(null); }
        @Override public void onCreateFailure(String s) { result.completeExceptionally(new IOException(s)); }
        @Override public void onSetFailure(String s) { onCreateFailure(s); }
        SessionDescription await() throws InterruptedException,IOException {
            try { return result.get(2,TimeUnit.SECONDS); }
            catch (ExecutionException | TimeoutException ex) { throw new IOException(ex); }
        }
    }

    String offer(Context context) throws InterruptedException,IOException {
        initialize(context);
        factory=PeerConnectionFactory.builder().createPeerConnectionFactory();
        IceServer stun=IceServer.builder("stun:stun.cloudflare.com:3478").createIceServer();
        pc=factory.createPeerConnection(new RTCConfiguration(Collections.singletonList(stun)),this);
        if (pc==null) throw new IOException();
        DataChannel.Init options=new DataChannel.Init();
        options.ordered=true; // default retransmit limits are unset (reliable).
        channel=pc.createDataChannel("share",options);
        if (channel==null) throw new IOException();
        channel.registerObserver(this);
        Description offer=new Description(),local=new Description();
        pc.createOffer(offer,new MediaConstraints());
        pc.setLocalDescription(local,offer.await());
        local.await();
        gathered.await(1000,TimeUnit.MILLISECONDS);
        return pc.getLocalDescription().description;
    }

    void answer(String sdp) throws InterruptedException,IOException {
        Description remote=new Description();
        pc.setRemoteDescription(remote,new SessionDescription(SessionDescription.Type.ANSWER,sdp));
        remote.await();
    }

    byte[] read(int timeout) throws InterruptedException,IOException {
        byte[] data=inbox.poll(timeout,TimeUnit.MILLISECONDS);
        if (data==null || data==FAILED) throw new IOException("Mirror interrupted");
        return data==END?null:data;
    }

    void verified() throws InterruptedException {
        ByteBuffer bytes=ByteBuffer.wrap("verified".getBytes(StandardCharsets.US_ASCII));
        if (channel.send(new DataChannel.Buffer(bytes,false))) Thread.sleep(150);
    }

    @Override public void onMessage(DataChannel.Buffer buffer) {
        if (stopped) return;
        int n=buffer.data.remaining();
        if (n<=0 || n>262144) { fail(); return; }
        byte[] bytes=new byte[n];
        buffer.data.get(bytes);
        if (!buffer.binary) {
            if (!"end".equals(new String(bytes,StandardCharsets.US_ASCII))) { fail(); return; }
            bytes=END;
        }
        if (!inbox.offer(bytes)) fail();
    }
    private void fail() {
        if (stopped) return;
        stopped=true;
        gathered.countDown();
        if (!inbox.offer(FAILED)) { inbox.clear(); inbox.offer(FAILED); }
    }
    @Override public void onStateChange() {
        if (!stopped && channel.state()==DataChannel.State.CLOSED) fail();
    }
    @Override public void onIceGatheringChange(IceGatheringState state) {
        if (state==IceGatheringState.COMPLETE) gathered.countDown();
    }
    @Override public void onIceConnectionChange(IceConnectionState state) {
        if (state==IceConnectionState.FAILED || state==IceConnectionState.CLOSED) fail();
    }
    @Override public void onSignalingChange(SignalingState state) {}
    @Override public void onIceCandidate(IceCandidate candidate) {}
    @Override public void onIceCandidatesRemoved(IceCandidate[] candidates) {}
    @Override public void onIceConnectionReceivingChange(boolean receiving) {}
    @Override public void onBufferedAmountChange(long previous) {}
    @Override public void onAddStream(MediaStream stream) {}
    @Override public void onRemoveStream(MediaStream stream) {}
    @Override public void onDataChannel(DataChannel other) { fail(); }
    @Override public void onRenegotiationNeeded() {}

    @Override public void close() {
        stopped=true;
        if (channel!=null) {
            channel.unregisterObserver();
            channel.close();
            channel.dispose();
        }
        if (pc!=null) pc.dispose();
        if (factory!=null) factory.dispose();
    }
}
