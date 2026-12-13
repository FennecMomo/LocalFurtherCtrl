package top.fennecmomo.localfurtherctrl;

import android.media.*;
import android.media.audiofx.AcousticEchoCanceler;
import java.io.*;
import java.nio.*;
import java.util.concurrent.*;
import java.util.function.Consumer;

// The video socket has one reader (frames) and one writer (opt-in microphone).
final class Microphone implements Closeable {
    private final OutputStream stream;
    private final Consumer<String> failed;
    private final ExecutorService recorder=Executors.newSingleThreadExecutor();
    private final ExecutorService sender=Executors.newSingleThreadExecutor();
    private final ArrayBlockingQueue<byte[]> queue=new ArrayBlockingQueue<>(4);
    private volatile int generation;
    private volatile boolean closed;
    private boolean started;

    Microphone(OutputStream stream,Consumer<String> failed) {
        this.stream=stream; this.failed=failed;
    }
    boolean enabled() { return !closed && (generation&1)==1; }
    synchronized void set(boolean on) {
        if (closed || enabled()==on) return;
        int id=++generation;
        queue.clear();
        if (on) {
            if (!started) { started=true; sender.execute(this::send); }
            recorder.execute(()->record(id));
        } else queue.offer(new byte[8]);
    }
    private void send() {
        try {
            while (!closed) {
                byte[] block=queue.take();
                if (enabled() || block.length==8) stream.write(block);
            }
        } catch (InterruptedException ignored) { }
        catch (IOException e) {
            close();
            failed.accept("麦克风通道已关闭，请重新连接");
        }
    }
    private void record(int id) {
        AudioRecord input=null;
        AcousticEchoCanceler echo=null;
        int hz=48000;
        try {
            if (closed || id!=generation) return;
            for (int rate:new int[]{48000,44100,16000}) {
                int min=AudioRecord.getMinBufferSize(rate,AudioFormat.CHANNEL_IN_MONO,AudioFormat.ENCODING_PCM_16BIT);
                if (min<=0) continue;
                try {
                    input=new AudioRecord(MediaRecorder.AudioSource.VOICE_COMMUNICATION,rate,
                            AudioFormat.CHANNEL_IN_MONO,AudioFormat.ENCODING_PCM_16BIT,Math.max(min,rate/10));
                } catch (IllegalArgumentException ignored) { continue; }
                if (input.getState()==AudioRecord.STATE_INITIALIZED) { hz=rate; break; }
                input.release(); input=null;
            }
            if (input==null) throw new IllegalStateException();
            if (AcousticEchoCanceler.isAvailable()) {
                try {
                    echo=AcousticEchoCanceler.create(input.getAudioSessionId());
                    if (echo!=null) echo.setEnabled(true);
                } catch (RuntimeException ignored) { }
            }
            if (closed || id!=generation) return;
            input.startRecording();
            if (input.getRecordingState()!=AudioRecord.RECORDSTATE_RECORDING) throw new IllegalStateException();
            short[] mono=new short[hz/50];
            while (!closed && id==generation) {
                int n=input.read(mono,0,mono.length);
                if (n<=0) throw new IllegalStateException();
                ByteBuffer packet=ByteBuffer.allocate(8+n*4).order(ByteOrder.LITTLE_ENDIAN);
                packet.putInt(hz).putInt(n*4);
                for (int i=0;i<n;i++) packet.putShort(mono[i]).putShort(mono[i]);
                synchronized(this) {
                    if (closed || id!=generation) break;
                    if (!queue.offer(packet.array())) { queue.poll(); queue.offer(packet.array()); }
                }
            }
        } catch (RuntimeException e) {
            synchronized(this) {
                if (!closed && id==generation) {
                    set(false);
                    failed.accept("无法读取麦克风，请检查录音权限和设备占用");
                }
            }
        } finally {
            if (echo!=null) echo.release();
            if (input!=null) input.release();
        }
    }
    public synchronized void close() {
        closed=true;
        queue.clear();
        recorder.shutdownNow();
        sender.shutdownNow();
    }
}
