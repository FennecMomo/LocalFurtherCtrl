package top.fennecmomo.localfurtherctrl;

import android.graphics.*;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.view.Surface;
import java.io.*;
import java.nio.*;

// H.264 goes straight to a TextureView. Fall back once to a persistent
// desktop canvas; changed JPEG bands must be applied in wire order.
final class Picture implements Closeable {
    private final RemoteView screen;
    private final MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
    private MediaCodec codec;
    private Surface surface;
    private boolean fallback, hasDesktop;
    private int width,height,sequence;
    private byte[] payload = new byte[65536];
    private Bitmap canvas;
    private final BitmapFactory.Options opts = new BitmapFactory.Options();

    Picture(RemoteView screen) { this.screen = screen; }
    String mode() { return (codec == null ? "JPEG" : "H.264") + "  ·  " + width + " × " + height; }
    private static void check(boolean ok) throws IOException {
        if (!ok) throw new IOException("画面格式错误");
    }

    boolean receive(DataInputStream in) throws Exception {
        int length = Integer.reverseBytes(in.readInt()), w = Integer.reverseBytes(in.readInt());
        int h = Integer.reverseBytes(in.readInt()), count = Integer.reverseBytes(in.readInt());
        int format = Integer.reverseBytes(in.readInt());
        in.readInt();
        check(length > 0 && length <= 16*1024*1024 && w > 0 && h > 0 && w <= 1920 && h <= 1920);
        if (width == 0) {
            width = w;
            height = h;
            screen.sizeVideo(w,h);
        }
        check(width == w && height == h);
        if (payload.length < length) payload = new byte[length];
        in.readFully(payload,0,length);
        if (format == 2) {
            check(count == 0 && length <= 4*1024*1024);
            if (fallback) return false;
            try { decodeAvc(length); return true; }
            catch (IOException | RuntimeException e) {
                fallback = true;
                close();
                return false;
            }
        }
        fallback = true;
        close();
        int rows = (height+127)/128;
        check((format == 0 || format == 1) && count > 0 && count <= rows && (hasDesktop || count == rows));
        if (canvas == null) canvas = Bitmap.createBitmap(w,h,Bitmap.Config.ARGB_8888);
        Canvas draw = new Canvas(canvas);
        ByteBuffer packet = ByteBuffer.wrap(payload,0,length).order(ByteOrder.LITTLE_ENDIAN);
        int last = -1;
        for (int i=0;i<count;i++) {
            check(packet.remaining() >= 16);
            int row=packet.getInt(), left=packet.getInt(), pixels=packet.getInt(), bytes=packet.getInt();
            check(row > last && row < rows && left >= 0 && pixels > 0 && pixels <= w-left &&
                    (hasDesktop || pixels == w) && bytes > 0 && bytes <= packet.remaining());
            int top = row*128;
            opts.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(payload,packet.position(),bytes,opts);
            check(opts.outWidth == pixels && opts.outHeight == Math.min(128,h-top));
            opts.inJustDecodeBounds = false;
            Bitmap strip = BitmapFactory.decodeByteArray(payload,packet.position(),bytes,opts);
            check(strip != null);
            draw.drawBitmap(strip,left,top,null);
            strip.recycle();
            packet.position(packet.position()+bytes);
            last = row;
        }
        check(!packet.hasRemaining());
        hasDesktop = true;
        screen.showBitmap(canvas);
        return true;
    }

    private void decodeAvc(int length) throws Exception {
        if (codec == null) {
            surface = screen.surface();
            MediaFormat fmt = MediaFormat.createVideoFormat("video/avc",width,height);
            fmt.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 2*1024*1024);
            codec = MediaCodec.createDecoderByType("video/avc");
            if (Build.VERSION.SDK_INT >= 30 && codec.getCodecInfo().getCapabilitiesForType("video/avc")
                    .isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency))
                fmt.setInteger(MediaFormat.KEY_LOW_LATENCY,1);
            codec.configure(fmt,surface,null,0);
            codec.start();
        }
        int index = codec.dequeueInputBuffer(80000);
        if (index < 0) throw new IOException();
        ByteBuffer bytes = codec.getInputBuffer(index);
        if (bytes == null || bytes.capacity() < length) throw new IOException();
        bytes.clear();
        bytes.put(payload,0,length);
        codec.queueInputBuffer(index,0,length,sequence++ * 16667L,0);
        // A host waits for receipts before sending more frames. Avoid a deadlock
        // with decoders that buffer multiple pictures before producing output.
        for (int i=0;i<4;i++) {
            int output = codec.dequeueOutputBuffer(info, sequence == 1 ? 400000 : 120000);
            if (output == MediaCodec.INFO_TRY_AGAIN_LATER) throw new IOException();
            if (output < 0) continue;
            codec.releaseOutputBuffer(output,true);
            screen.showVideo();
            return;
        }
        throw new IOException();
    }

    public void close() {
        if (codec != null) { codec.release(); codec = null; }
        if (surface != null) { surface.release(); surface = null; }
    }
}
