package top.fennecmomo.localfurtherctrl;

import android.content.Context;
import android.graphics.*;
import android.view.*;

final class MousePad extends View {
    private final RemoteView screen;
    private final Paint ink=new Paint(Paint.ANTI_ALIAS_FLAG);
    private final int slop;
    private float fx=.92f,fy=.91f,startX,startY,lastX,lastY;
    private boolean moving, tracking;
    private int button;
    private final Runnable down = this::hold;

    MousePad(Context context, RemoteView owner) {
        super(context);
        screen=owner;
        slop=ViewConfiguration.get(context).getScaledTouchSlop();
        setContentDescription("虚拟鼠标，左键、中键、右键，拖动移动指针");
    }
    private float rangeX() { return Math.max(0,screen.getWidth()-getWidth()); }
    private float rangeY() { return Math.max(0,screen.getHeight()-getHeight()); }
    void place() {
        setX(fx*rangeX()); setY(fy*rangeY());
    }
    void reset() {
        removeCallbacks(down);
        button=0;
        moving=tracking=false;
        invalidate();
    }
    private void hold() {
        if (!tracking || button==0) return;
        screen.press(button);
        performHapticFeedback(HapticFeedbackConstants.LONG_PRESS);
    }
    public boolean onTouchEvent(MotionEvent event) {
        if (!isEnabled()) return true;
        int action=event.getActionMasked();
        float x=event.getRawX(), y=event.getRawY();
        if (action==MotionEvent.ACTION_DOWN) {
            reset();
            tracking=true;
            startX=lastX=x; startY=lastY=y;
            if (event.getY()<getHeight()*.54f) {
                float column=event.getX()/getWidth();
                button=column<.35f ? 1 : column>.65f ? 2 : 3;
                postDelayed(down,ViewConfiguration.getLongPressTimeout());
            }
            invalidate();
        } else if (action==MotionEvent.ACTION_CANCEL || action==MotionEvent.ACTION_POINTER_DOWN) {
            screen.releaseButton(false);
            reset();
        } else if (tracking && action==MotionEvent.ACTION_MOVE) {
            if (!moving && Math.hypot(x-startX,y-startY)>slop) {
                moving=true;
                removeCallbacks(down);
                button=0;
                invalidate();
            }
            if (moving) {
                float dx=x-lastX, dy=y-lastY;
                // Raw deltas remain useful when the control has reached an edge.
                fx=Math.max(0,Math.min(1,(getX()+dx)/Math.max(1,rangeX())));
                fy=Math.max(0,Math.min(1,(getY()+dy)/Math.max(1,rangeY())));
                place();
                screen.moveBy(dx,dy);
                lastX=x; lastY=y;
            }
        } else if (tracking && action==MotionEvent.ACTION_UP) {
            if (button!=0) screen.press(button);
            screen.releaseButton(!moving);
            reset();
        }
        return true;
    }
    @Override protected void onDraw(Canvas c) {
        c.scale(getWidth()/138f,getHeight()/130f);
        ink.setStyle(Paint.Style.FILL);
        ink.setColor(0xe5102937);
        RectF shape=new RectF(2,2,136,128);
        Path body=new Path();
        body.addRoundRect(shape,new float[]{40,40,40,40,58,54,58,54},Path.Direction.CW);
        c.drawPath(body,ink);
        c.save(); c.clipPath(body);
        ink.setColor(0xff335160); c.drawRect(2,2,136,69,ink);
        ink.setColor(0xff203d4b); c.drawRect(49,2,89,69,ink);
        if (button!=0) {
            ink.setColor(0xff007d6d);
            c.drawRect(button==1?2:button==3?49:89,2,button==1?49:button==3?89:136,69,ink);
        }
        ink.setColor(0xff0b2230); ink.setStrokeWidth(2);
        c.drawLine(49,2,49,69,ink); c.drawLine(89,2,89,69,ink); c.drawLine(0,69,138,69,ink);
        ink.setTextAlign(Paint.Align.CENTER); ink.setTextSize(16); ink.setFakeBoldText(true); ink.setColor(Color.WHITE);
        c.drawText("左",26,44,ink); c.drawText("右",112,44,ink);
        ink.setColor(0xff80e6d0); c.drawRoundRect(63,12,75,35,6,6,ink);
        ink.setColor(0xff193846);
        for (int y=18;y<=30;y+=4) c.drawLine(65,y,73,y,ink);
        ink.setColor(0xffffffff); ink.setTextSize(14); c.drawText("中",69,55,ink);
        ink.setColor(0xffa8dbd6); ink.setFakeBoldText(false); ink.setTextSize(12);
        c.drawText("拖动指针",69,96,ink);
        ink.setColor(0xff74afad); c.drawRoundRect(52,106,86,109,2,2,ink);
        c.restore();
        ink.setColor(0xee80e6d0); ink.setStyle(Paint.Style.STROKE); ink.setStrokeWidth(1.7f);
        c.drawPath(body,ink);
    }
}
