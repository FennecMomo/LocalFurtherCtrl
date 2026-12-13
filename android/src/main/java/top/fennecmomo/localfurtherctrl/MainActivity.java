package top.fennecmomo.localfurtherctrl;

import android.app.*;
import android.content.res.Configuration;
import android.graphics.*;
import android.graphics.drawable.*;
import android.os.*;
import android.view.*;
import android.widget.*;
import java.util.*;
import java.util.List;

public final class MainActivity extends Activity {
    private static final int INK=0xff122835, PAPER=0xfff3f7f9, TEAL=0xff007663, MINT=0xff80e6d0,
            SLATE=0xff58717e, PALE=0xffddf6ee, WHITE=Color.WHITE;
    private FrameLayout root;
    private LinearLayout list;
    private TextView network, count, stats, cover, speaker, gesture;
    private CheckBox sound;
    private boolean full;
    private View header, toolbar, leaveFull;
    private TextView fast, clear;
    private boolean balanced=true, withSound=true, active, paused;
    private Discovery discovery;
    private Session session;
    private AlertDialog dialog;
    private String listKey = "";
    private int dp(int n) { return Math.round(n*getResources().getDisplayMetrics().density); }
    private LinearLayout column() { LinearLayout l=new LinearLayout(this); l.setOrientation(LinearLayout.VERTICAL); return l; }
    private LinearLayout row() { LinearLayout l=new LinearLayout(this); l.setGravity(Gravity.CENTER_VERTICAL); return l; }
    private LinearLayout.LayoutParams box(int w,int h) { return new LinearLayout.LayoutParams(w<0?w:dp(w),h<0?h:dp(h)); }
    private LinearLayout.LayoutParams grow(int h) { return new LinearLayout.LayoutParams(0,h<0?h:dp(h),1); }
    private void pad(View v,int x,int y) { v.setPadding(dp(x),dp(y),dp(x),dp(y)); }
    private void space(LinearLayout l,int n) { l.addView(new Space(this),box(n,n)); }
    private GradientDrawable round(int color,int r) {
        GradientDrawable d=new GradientDrawable();
        d.setColor(color); d.setCornerRadius(dp(r)); return d;
    }
    private TextView text(String value,int size,int color,boolean bold) {
        TextView t=new TextView(this);
        t.setText(value); t.setTextSize(size); t.setTextColor(color); t.setGravity(Gravity.CENTER_VERTICAL);
        t.setTypeface(Typeface.DEFAULT,bold?Typeface.BOLD:Typeface.NORMAL);
        t.setIncludeFontPadding(false); t.setLineSpacing(dp(3),1);
        return t;
    }
    private void single(TextView t) {
        t.setSingleLine();
        t.setEllipsize(android.text.TextUtils.TruncateAt.END);
    }
    private void buttonStyle(View v,int color) {
        v.setBackground(new RippleDrawable(android.content.res.ColorStateList.valueOf(0x33009580),round(color,12),null));
    }
    private TextView button(String label,int fg,int bg,Runnable action) {
        TextView t=text(label,14,fg,true);
        t.setGravity(Gravity.CENTER); t.setMinWidth(dp(48)); pad(t,12,0);
        buttonStyle(t,bg);
        t.setOnClickListener(v -> action.run());
        return t;
    }

    @Override public void onCreate(Bundle saved) {
        super.onCreate(saved);
        systemBars(false);
        root=new FrameLayout(this);
        root.setBackgroundColor(INK);
        root.setOnApplyWindowInsetsListener((v,i)->{
            v.setPadding(i.getSystemWindowInsetLeft(),i.getSystemWindowInsetTop(),
                    i.getSystemWindowInsetRight(),i.getSystemWindowInsetBottom());
            return i;
        });
        setContentView(root);
        home();
    }

    @Override public void onStart() {
        super.onStart();
        active=true;
        discovery = new Discovery(this,(label,peers)->runOnUiThread(()->{
            if (!active || session!=null) return;
            network.setText(label);
            show(peers);
        }));
    }
    @Override public void onStop() {
        active=false;
        if (session!=null) session.finish("");
        discovery.close();
        super.onStop();
    }
    @Override public void onWindowFocusChanged(boolean focus) {
        super.onWindowFocusChanged(focus);
        if (!focus && session!=null) { session.screen.cancelTouch(); session.release(); }
    }
    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (session!=null) gesture.setVisibility(full || landscape()?View.GONE:View.VISIBLE);
    }
    private boolean landscape() {
        return getResources().getConfiguration().orientation == Configuration.ORIENTATION_LANDSCAPE;
    }
    private void home() {
        if (full) setFull(false);
        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        root.removeAllViews();
        listKey="";
        ScrollView scroll=new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setBackgroundColor(PAPER);
        root.addView(scroll);
        LinearLayout page=column();
        scroll.addView(page);
        LinearLayout top=column(); top.setBackgroundColor(INK); pad(top,22,21);
        page.addView(top,box(-1,-2));
        LinearLayout brand=row();
        ImageView mark=new ImageView(this); mark.setImageResource(R.drawable.brand);
        brand.addView(mark,box(39,39)); space(brand,8);
        brand.addView(text("LocalFurtherCtrl",19,WHITE,true),grow(-2));
        TextView tag=text("局域网直连",11,MINT,true);
        tag.setBackground(round(0xff203f48,18)); pad(tag,11,6);
        brand.addView(tag);
        top.addView(brand);
        space(top,16);
        network=text("正在查找 Wi-Fi…",14,0xffc3d8de,false);
        top.addView(network);
        LinearLayout main=column(); pad(main,20,20); page.addView(main,box(-1,-2));
        LinearLayout head=row();
        head.addView(text("附近的电脑",21,INK,true));
        space(head,9);
        count=text("0",14,TEAL,true);
        head.addView(count,grow(-2));
        head.addView(button("刷新",TEAL,PALE,()->{
            discovery.scan();
            toast("已请求刷新");
        }),box(70,42));
        main.addView(head);
        space(main,14);
        list=column(); main.addView(list,box(-1,-2));
        show(Collections.emptyList());
        space(main,14);
        LinearLayout options=column();
        options.setBackground(round(WHITE,18)); pad(options,18,17);
        options.addView(text("连接设置",16,INK,true));
        space(options,14);
        LinearLayout modes=row(); modes.setBackground(round(PAPER,13)); pad(modes,4,4);
        fast=button("流畅  720p",SLATE,PAPER,()->select(false));
        clear=button("均衡  1080p",SLATE,PAPER,()->select(true));
        modes.addView(fast,grow(42)); modes.addView(clear,grow(42));
        select(balanced);
        options.addView(modes);
        space(options,12);
        sound=new CheckBox(this);
        sound.setText("  播放电脑声音"); sound.setTextSize(15); sound.setTextColor(INK);
        sound.setChecked(withSound);
        sound.setOnCheckedChangeListener((b,value)->withSound=value);
        options.addView(sound,box(-1,44));
        main.addView(options,box(-1,-2));
        space(main,22);
        main.addView(text("使用手势",15,INK,true));
        space(main,8);
        main.addView(text("轻点左键，长按右键，单指拖动。\n双指滚动或缩放，放大后双指平移。",14,SLATE,false));
        space(main,18);
        main.addView(text("仅在可信 Wi-Fi 下使用   ·   0.7.0",12,SLATE,false));
    }

    private void select(boolean high) {
        balanced=high;
        buttonStyle(clear,high?TEAL:PAPER); clear.setTextColor(high?WHITE:SLATE);
        buttonStyle(fast,high?PAPER:TEAL); fast.setTextColor(high?SLATE:WHITE);
    }

    private void show(List<Discovery.Peer> peers) {
        StringBuilder signature = new StringBuilder("#");
        for (Discovery.Peer p:peers)
            signature.append(p.address).append(p.state).append(p.fingerprint).append(p.name);
        if (listKey.contentEquals(signature)) return;
        listKey=signature.toString();
        list.removeAllViews();
        count.setText(String.valueOf(peers.size()));
        if (peers.isEmpty()) {
            LinearLayout empty=column();
            empty.setGravity(Gravity.CENTER);
            empty.setBackground(round(WHITE,18)); pad(empty,18,22);
            empty.addView(new Monitor(),box(64,54)); space(empty,10);
            TextView searching=text("正在查找电脑",17,INK,true);
            searching.setGravity(Gravity.CENTER);
            empty.addView(searching);
            space(empty,9);
            TextView guide=text("在同一网络的电脑上打开 LocalFurtherCtrl\n并保持「允许局域网接入」",13,SLATE,false);
            guide.setGravity(Gravity.CENTER);
            empty.addView(guide);
            list.addView(empty,box(-1,-2));
            space(list,6);
            return;
        }
        for (Discovery.Peer peer:peers) {
            LinearLayout card=row();
            buttonStyle(card,WHITE); pad(card,14,16);
            Monitor icon=new Monitor(); icon.setBackground(round(PALE,12));
            card.addView(icon,box(46,46)); space(card,12);
            LinearLayout name=column();
            TextView title=text(peer.name,16,INK,true); single(title);
            name.addView(title); space(name,5);
            name.addView(text(peer.address.getHostAddress(),13,SLATE,false));
            card.addView(name,grow(-2)); space(card,6);
            card.addView(text(peer.state==0?"连接  ›":peer.state==1?"使用中":"已暂停",14,peer.state==0?TEAL:SLATE,true));
            if (peer.state==0) card.setOnClickListener(v->connect(peer));
            list.addView(card,box(-1,-2));
            space(list,10);
        }
    }

    private final class Monitor extends View {
        final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        Monitor() { super(MainActivity.this); }
        protected void onDraw(Canvas c) {
            float s=getWidth()/48f;
            c.translate(0,(getHeight()-48*s)/2);
            c.scale(s,s);
            paint.setStyle(Paint.Style.STROKE); paint.setStrokeWidth(2.3f); paint.setStrokeCap(Paint.Cap.ROUND);
            paint.setColor(TEAL);
            c.drawRoundRect(9,11,39,32,3,3,paint);
            c.drawLine(24,32,24,37,paint); c.drawLine(17,37,31,37,paint);
            paint.setColor(0xff49bfa7);
            c.drawLine(16,25,21,20,paint); c.drawLine(21,20,25,24,paint); c.drawLine(25,24,32,17,paint);
        }
    }

    private void connect(Discovery.Peer peer) {
        if (session!=null || !active) return;
        paused=false;
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        root.removeAllViews();
        LinearLayout page=column(); page.setBackgroundColor(INK); root.addView(page);
        LinearLayout bar=row(); header=bar; pad(bar,10,4);
        LinearLayout title=column();
        TextView name=text(peer.name,14,WHITE,true); single(name); title.addView(name);
        stats=text("正在连接…",11,MINT,false); single(stats); title.addView(stats);
        bar.addView(title,grow(-2));
        bar.addView(button("全屏",MINT,0xff244353,()->setFull(true)),box(66,40));
        space(bar,8);
        bar.addView(button("断开",0xffffc6bb,0xff472f32,this::disconnect),box(66,40));
        page.addView(bar,box(-1,52));
        FrameLayout frame=new FrameLayout(this);
        page.addView(frame,new LinearLayout.LayoutParams(-1,0,1));
        RemoteView screen=new RemoteView(this);
        frame.addView(screen);
        cover=text("正在连接电脑…",16,WHITE,true); cover.setGravity(Gravity.CENTER);
        cover.setBackgroundColor(0xff0a1922); cover.setClickable(true);
        frame.addView(cover);
        leaveFull=button("收起",MINT,0xdd244353,()->setFull(false));
        leaveFull.setContentDescription("退出全屏");
        leaveFull.setVisibility(View.GONE);
        FrameLayout.LayoutParams chip = new FrameLayout.LayoutParams(dp(62),dp(40),Gravity.END|Gravity.CENTER_VERTICAL);
        chip.setMargins(dp(6),dp(6),dp(6),dp(6));
        frame.addView(leaveFull,chip);
        gesture=text("轻点左键  ·  长按右键  ·  双指滚动或缩放",12,0xffb1c8d0,false);
        gesture.setGravity(Gravity.CENTER);
        gesture.setVisibility(landscape()?View.GONE:View.VISIBLE);
        page.addView(gesture,box(-1,38));
        HorizontalScrollView scroll=new HorizontalScrollView(this);
        toolbar=scroll;
        scroll.setHorizontalScrollBarEnabled(false);
        LinearLayout tools=row(); pad(tools,8,5);
        scroll.addView(tools);
        tool(tools,"输入",this::input);
        tool(tools,"适应",screen::fit);
        speaker=tool(tools,"静音",()->speaker.setText(session.toggleSound()?"开声音":"静音"));
        speaker.setVisibility(View.GONE);
        tool(tools,"Esc",()->session.key(27));
        tool(tools,"回车",()->session.key(13));
        tool(tools,"退格",()->session.key(8));
        tool(tools,"Tab",()->session.key(9));
        tool(tools,"复制",()->chord(67));
        tool(tools,"粘贴",()->chord(86));
        page.addView(scroll,box(-1,54));
        screen.onFirstFrame=()->{ if (session != null && session.screen==screen && !paused) cover.setVisibility(View.GONE); };
        session=new Session(discovery,peer,screen,balanced,withSound,new Session.Listener() {
            void ui(Runnable work) { runOnUiThread(()->{ if (session!=null && session.screen==screen) work.run(); }); }
            public void status(String value) { ui(()->stats.setText(value)); }
            public void sound(boolean ok) { ui(()->speaker.setVisibility(ok?View.VISIBLE:View.GONE)); }
            public void paused(boolean wait) { ui(()->{
                paused=wait;
                screen.pause(wait);
                cover.setText("连接已保持\n请在电脑上处理授权或返回桌面");
                cover.setVisibility(wait?View.VISIBLE:View.GONE);
            }); }
            public void ended(String reason) { ui(()->{
                session=null;
                if (dialog!=null) dialog.dismiss();
                home();
                if (active) {
                    discovery.idle();
                    if (!reason.isEmpty()) toast(reason);
                }
            }); }
        });
        screen.bind(session);
        session.start();
    }
    private void systemBars(boolean hidden) {
        int layout=View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION;
        if (hidden) layout |= View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY |
                View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION;
        getWindow().getDecorView().setSystemUiVisibility(layout);
    }
    private void setFull(boolean value) {
        full=value;
        header.setVisibility(full?View.GONE:View.VISIBLE);
        toolbar.setVisibility(full?View.GONE:View.VISIBLE);
        gesture.setVisibility(full || landscape()?View.GONE:View.VISIBLE);
        leaveFull.setVisibility(full?View.VISIBLE:View.GONE);
        systemBars(full);
    }
    private TextView tool(LinearLayout row,String label,Runnable action) {
        TextView t=button(label,WHITE,0xff244353,()->{ if (session!=null && !paused) action.run(); });
        row.addView(t,box(-2,44)); space(row,6);
        return t;
    }
    private void chord(int key) {
        session.send(Session.KEY_DOWN,17,0,0); session.key(key); session.send(Session.KEY_UP,17,0,0);
    }
    private void input() {
        EditText field=new EditText(this);
        field.setHint("输入要发送到电脑的文字");
        field.setMaxLines(5);
        field.setFilters(new android.text.InputFilter[]{new android.text.InputFilter.LengthFilter(200)});
        FrameLayout holder=new FrameLayout(this); pad(holder,20,10); holder.addView(field);
        dialog=new AlertDialog.Builder(this).setTitle("发送文字").setView(holder)
                .setNegativeButton("取消",null).setPositiveButton("发送",(d,w)->{
                    if (session!=null && !paused) session.text(field.getText().toString());
                }).create();
        dialog.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE);
        dialog.show();
        field.requestFocus();
    }
    private void toast(String s) { Toast.makeText(this,s,Toast.LENGTH_SHORT).show(); }
    private void disconnect() {
        if (session!=null) session.finish("已断开连接");
    }
    @Override public void onBackPressed() {
        if (full) setFull(false); else if (session!=null) disconnect(); else super.onBackPressed();
    }
}
