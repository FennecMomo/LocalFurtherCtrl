package top.fennecmomo.localfurtherctrl;

import android.content.Context;
import android.graphics.*;
import android.view.*;
import android.widget.*;
import java.io.IOException;
import java.util.concurrent.*;

final class RemoteView extends FrameLayout {
    private final FrameLayout content;
    private final TextureView video;
    private final ImageView image;
    private final CountDownLatch available = new CountDownLatch(1);
    private final float density;
    private final int slop;
    private int width, height;
    private Bitmap front;
    private Canvas target;
    private volatile boolean shown;
    private boolean enabled, drag, multi, right, tap;
    private float zoom=1, panX, panY, downX, downY, lastX, lastY, distance, scroll;
    private float savedZoom, pinchZoom;
    private Session session;
    private final Pointer pointer;
    Runnable onFirstFrame, onLeftClick, onCancelClick;
    private boolean mouseMode=true, typing;
    private float savedX,savedY;
    private float baseWidth, baseHeight;
    private int held;
    final MousePad pad;

    RemoteView(Context ctx) {
        super(ctx);
        density = getResources().getDisplayMetrics().density;
        slop = ViewConfiguration.get(ctx).getScaledTouchSlop();
        setBackgroundColor(0xff08151d);
        content = new FrameLayout(ctx);
        addView(content,new LayoutParams(-1,-1,Gravity.CENTER));
        video = new TextureView(ctx);
        video.setSurfaceTextureListener(new TextureView.SurfaceTextureListener() {
            public void onSurfaceTextureAvailable(SurfaceTexture t, int w, int h) { available.countDown(); }
            public void onSurfaceTextureSizeChanged(SurfaceTexture t,int w,int h) { }
            public void onSurfaceTextureUpdated(SurfaceTexture t) { }
            public boolean onSurfaceTextureDestroyed(SurfaceTexture t) { return true; }
        });
        content.addView(video,new LayoutParams(-1,-1));
        image = new ImageView(ctx);
        image.setScaleType(ImageView.ScaleType.FIT_XY);
        content.addView(image,new LayoutParams(-1,-1));
        pointer = new Pointer(ctx);
        addView(pointer,new LayoutParams(-1,-1));
        pad = new MousePad(ctx,this);
        addView(pad,new LayoutParams(Math.round(138*density),Math.round(130*density)));
    }

    void bind(Session s) { session = s; }
    void pause(boolean paused) {
        cancelTouch();
        enabled = shown && !paused;
        pad.setEnabled(enabled);
    }
    void sizeVideo(int w,int h) {
        post(() -> { width = w; height = h; fit(); });
    }
    Surface surface() throws Exception {
        if (!available.await(2,TimeUnit.SECONDS)) throw new IOException();
        SurfaceTexture texture = video.getSurfaceTexture();
        if (texture == null) throw new IOException();
        return new Surface(texture);
    }
    private void show() {
        if (shown) return;
        shown = true;
        enabled = true;
        if (onFirstFrame != null) onFirstFrame.run();
    }
    void showVideo() { if (!shown) post(this::show); }

    void showBitmap(Bitmap pixels) throws Exception {
        // The decoder cannot mutate its canvas while the UI copies it.
        CountDownLatch done = new CountDownLatch(1);
        post(() -> {
            try {
                if (front == null) {
                    video.setVisibility(GONE);
                    front = Bitmap.createBitmap(pixels.getWidth(),pixels.getHeight(),Bitmap.Config.ARGB_8888);
                    target = new Canvas(front);
                    image.setImageBitmap(front);
                }
                target.drawBitmap(pixels,0,0,null);
                image.invalidate();
                show();
            } finally { done.countDown(); }
        });
        if (!done.await(2, TimeUnit.SECONDS)) throw new IOException("画面未响应");
    }

    protected void onSizeChanged(int w,int h,int oldW,int oldH) {
        post(() -> {
            // Preserve the focal point when the IME consumes part of the screen.
            if (typing) focusText();
            else if (oldW==w && oldH>0) {
                float previousWidth=baseWidth, previousHeight=baseHeight;
                if (!layoutImage()) return;
                if (previousWidth>0 && previousHeight>0) {
                    panX*=baseWidth/previousWidth;
                    panY*=baseHeight/previousHeight;
                }
                adjust();
            } else fit();
            pad.place();
        });
    }
    void typing(boolean value) {
        if (typing==value) return;
        typing=value;
        if (value) {
            savedX=panX/Math.max(1,baseWidth);
            savedY=panY/Math.max(1,baseHeight);
            savedZoom=zoom;
            pad.setVisibility(GONE);
            focusText();
        } else {
            pad.setVisibility(mouseMode?VISIBLE:GONE);
            zoom=savedZoom;
            panX=savedX*baseWidth;
            panY=savedY*baseHeight;
            adjust();
        }
    }
    private void focusText() {
        if (!layoutImage()) return;
        // In landscape, keep the input target readable instead of fitting the
        // entire desktop into the thin strip left above the soft keyboard.
        zoom=Math.max(savedZoom,Math.min(5f,getWidth()/baseWidth));
        panX=(.5f-pointer.px)*baseWidth*zoom;
        panY=(.5f-pointer.py)*baseHeight*zoom;
        adjust();
    }
    private boolean layoutImage() {
        if (width==0 || getWidth()==0 || getHeight()==0) return false;
        cancelTouch();
        float ratio = Math.min((float)getWidth()/width,(float)getHeight()/height);
        baseWidth=Math.max(1,Math.round(width*ratio));
        baseHeight=Math.max(1,Math.round(height*ratio));
        content.setLayoutParams(new LayoutParams((int)baseWidth,(int)baseHeight,Gravity.CENTER));
        return true;
    }
    void fit() {
        if (!layoutImage()) return;
        zoom=1;
        panX=panY=0;
        adjust();
    }
    boolean mouseMode() { return mouseMode; }
    void toggleMode() {
        cancelTouch();
        mouseMode=!mouseMode;
        pad.setVisibility(mouseMode?VISIBLE:GONE);
        if (mouseMode) pad.post(pad::place);
        pointer.invalidate();
    }
    void enlarge() {
        if (zoom>=1.5f) { fit(); return; }
        zoom=2;
        panX=(.5f-pointer.px)*baseWidth*zoom;
        panY=(.5f-pointer.py)*baseHeight*zoom;
        adjust();
    }
    private static float bound(float value, float max) {
        return Math.max(-max,Math.min(max,value));
    }
    private void adjust() {
        panX = bound(panX, Math.max(0,(baseWidth*zoom-getWidth())/2f));
        panY = bound(panY, Math.max(0,(baseHeight*zoom-getHeight())/2f));
        content.setScaleX(zoom);
        content.setScaleY(zoom);
        content.setTranslationX(panX);
        content.setTranslationY(panY);
        pointer.invalidate();
    }
    private float u(float x) { return (x-getWidth()/2f-panX)/(content.getWidth()*zoom)+0.5f; }
    private float v(float y) { return (y-getHeight()/2f-panY)/(content.getHeight()*zoom)+0.5f; }

    private final class Pointer extends View {
        final Paint pen = new Paint(Paint.ANTI_ALIAS_FLAG);
        float px = .5f, py = .5f;
        Pointer(Context c) { super(c); }
        protected void onDraw(Canvas c) {
            if (px < 0) return;
            float x = getWidth()/2f+panX+(px-.5f)*baseWidth*zoom;
            float y = getHeight()/2f+panY+(py-.5f)*baseHeight*zoom;
            if (mouseMode) {
                c.translate(x,y); c.scale(density,density);
                Path arrow = new Path();
                arrow.moveTo(0,0); arrow.lineTo(2,20); arrow.lineTo(6.5f,15);
                arrow.lineTo(10,22); arrow.lineTo(14,20); arrow.lineTo(10.5f,13);
                arrow.lineTo(17,13); arrow.close();
                pen.setStrokeJoin(Paint.Join.ROUND);
                pen.setStyle(Paint.Style.FILL_AND_STROKE); pen.setStrokeWidth(3);
                pen.setColor(0xff092332); c.drawPath(arrow,pen);
                pen.setStyle(Paint.Style.FILL);
                pen.setColor(held!=0?0xffffc681:0xff80f6db); c.drawPath(arrow,pen);
                return;
            }
            pen.setStyle(Paint.Style.STROKE);
            pen.setColor(0xaa102431);
            pen.setStrokeWidth(3*density);
            c.drawCircle(x,y,8*density,pen);
            pen.setColor(0xff7df6d7);
            pen.setStrokeWidth(1.5f*density);
            c.drawCircle(x,y,8*density,pen);
            c.drawPoint(x,y,pen);
        }
    }
    private void mouse(int op, float x,float y,int value) {
        pointer.px = Math.max(0,Math.min(1,u(x)));
        pointer.py = Math.max(0,Math.min(1,v(y)));
        pointer.invalidate();
        atPointer(op,value);
    }
    private void atPointer(int op,int value) {
        session.send(op,Math.round(pointer.px*65535),Math.round(pointer.py*65535),value);
    }
    void moveBy(float dx,float dy) {
        if (!enabled || baseWidth==0) return;
        pointer.px=Math.max(0,Math.min(1,pointer.px+1.45f*dx/(baseWidth*zoom)));
        pointer.py=Math.max(0,Math.min(1,pointer.py+1.45f*dy/(baseHeight*zoom)));
        float x=panX+(pointer.px-.5f)*baseWidth*zoom;
        float y=panY+(pointer.py-.5f)*baseHeight*zoom;
        panX+=bound(x,Math.max(0,getWidth()/2f-22*density))-x;
        panY+=bound(y,Math.max(0,getHeight()/2f-22*density))-y;
        adjust();
        atPointer(Session.MOVE,0);
    }
    void press(int button) {
        if (!enabled || held!=0) return;
        onCancelClick.run();
        held=button;
        atPointer(Session.DOWN,button);
        pointer.invalidate();
    }
    void releaseButton(boolean click) {
        if (held==0) return;
        atPointer(Session.UP,held);
        if (held==1 && click) onLeftClick.run();
        held=0;
        pointer.invalidate();
    }
    private final Runnable hold = () -> {
        if (!tap || !enabled) return;
        right = true;
        performHapticFeedback(HapticFeedbackConstants.LONG_PRESS);
        mouse(Session.DOWN,downX,downY,2);
        mouse(Session.UP,downX,downY,2);
    };
    void cancelTouch() {
        removeCallbacks(hold);
        pad.reset();
        releaseButton(false);
        if (session != null && drag && !mouseMode) session.release();
        drag=multi=tap=right=false;
    }
    public boolean onTouchEvent(MotionEvent e) {
        if (!enabled || session == null || content.getWidth() == 0) return false;
        int action=e.getActionMasked();
        float x=e.getX(), y=e.getY();
        if (action==MotionEvent.ACTION_DOWN) {
            cancelTouch();
            downX=x; downY=y;
            tap = u(x)>=0 && u(x)<=1 && v(y)>=0 && v(y)<=1;
            lastX=x; lastY=y;
            onCancelClick.run();
            if (tap && !mouseMode) postDelayed(hold, ViewConfiguration.getLongPressTimeout());
        } else if (action==MotionEvent.ACTION_POINTER_DOWN && e.getPointerCount()==2) {
            cancelTouch();
            multi=true;
            lastX=(e.getX(1)+x)/2; lastY=(e.getY(1)+y)/2;
            distance=Math.max(1,(float)Math.hypot(x-e.getX(1),y-e.getY(1)));
            pinchZoom=zoom;
            scroll=0;
        } else if (action==MotionEvent.ACTION_MOVE && multi && e.getPointerCount()==2) {
            float cx=(e.getX(1)+x)/2, cy=(e.getY(1)+y)/2;
            float next=Math.max(1, Math.min(5,pinchZoom*(float)Math.hypot(x-e.getX(1),y-e.getY(1))/distance));
            if (zoom==1 && next<1.08f && pinchZoom==1) {
                scroll+=cy-lastY;
                int steps=(int)(scroll/(22*density));
                if (steps!=0) {
                    if (mouseMode) atPointer(Session.WHEEL,steps*120);
                    else mouse(Session.WHEEL,cx,cy,steps*120);
                    scroll-=steps*22*density;
                }
            } else {
                panX=cx-getWidth()/2f-(lastX-getWidth()/2f-panX)*next/zoom;
                panY=cy-getHeight()/2f-(lastY-getHeight()/2f-panY)*next/zoom;
                zoom=next;
                adjust();
            }
            lastX=cx; lastY=cy;
        } else if (action==MotionEvent.ACTION_MOVE && mouseMode && !multi) {
            if (drag || Math.hypot(x-downX,y-downY)>slop) {
                drag=true;
                panX+=x-lastX; panY+=y-lastY;
                adjust();
            }
            lastX=x; lastY=y;
        } else if (action==MotionEvent.ACTION_MOVE && tap && !multi && !right) {
            if (!drag && Math.hypot(x-downX,y-downY)>slop) {
                removeCallbacks(hold);
                drag=true;
                mouse(Session.DOWN,downX,downY,1);
            }
            if (drag) mouse(Session.MOVE,x,y,0);
        } else if (action==MotionEvent.ACTION_UP || action==MotionEvent.ACTION_CANCEL) {
            if (action==MotionEvent.ACTION_UP && tap && !multi && !right) {
                if (mouseMode) {
                    if (!drag && typing) {
                        mouse(Session.DOWN,x,y,1);
                        mouse(Session.UP,x,y,1);
                        onLeftClick.run();
                    } else if (!drag) mouse(Session.MOVE,x,y,0);
                } else {
                    if (!drag) mouse(Session.DOWN,x,y,1);
                    mouse(Session.UP,x,y,1);
                    if (!drag) onLeftClick.run();
                }
                drag=false;
            }
            cancelTouch();
        }
        return true;
    }
}
