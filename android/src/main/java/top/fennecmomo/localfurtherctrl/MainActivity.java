package top.fennecmomo.localfurtherctrl;

import android.app.*;
import android.Manifest;
import android.content.pm.*;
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
    private TextView network, count, stats, cover, speaker, rotate, orientation, expand, mode;
    private TextView info, type, mic, guide, orb;
    private FrameLayout menu;
    private KeyboardBridge keyboard;
    private boolean hasAudio, muted, live;
    private float orbX=1, orbY=.13f;
    private int query,voiceRoute;
    private Session pendingMic;
    private CheckBox sound;
    private boolean full;
    private View header, inputBar;
    private TextView fast, clear;
    private boolean balanced=true, withSound=true, active, paused;
    private Discovery discovery;
    private UpdateScreen update;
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
    }

    @Override public void onStart() {
        super.onStart();
        active=true;
        if (update==null) {
            root.removeAllViews();
            update=new UpdateScreen(this,root,this::admit);
            update.start();
        }
        update.resume();
    }
    private void admit() {
        if (!active || update==null) return;
        update.close();
        update=null;
        home();
        discovery = new Discovery(this,(label,peers)->runOnUiThread(()->{
            if (!active || session!=null) return;
            network.setText(label);
            show(peers);
        }));
    }
    @Override public void onStop() {
        active=false;
        if (session!=null) session.finish("");
        if (discovery!=null) { discovery.close(); discovery=null; }
        if (update!=null) update.pause();
        super.onStop();
    }
    @Override public void onDestroy() {
        if (update!=null) update.close();
        super.onDestroy();
    }
    @Override protected void onActivityResult(int request,int result,android.content.Intent data) {
        super.onActivityResult(request,result,data);
        if (update!=null) update.returned(request);
    }
    @Override public void onWindowFocusChanged(boolean focus) {
        super.onWindowFocusChanged(focus);
        if (!focus && session!=null) { session.screen.cancelTouch(); session.release(); }
    }
    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (session!=null) refreshMenu();
    }
    private boolean landscape() {
        return getResources().getConfiguration().orientation == Configuration.ORIENTATION_LANDSCAPE;
    }
    private void home() {
        if (full) { full=false; systemBars(false); }
        if (getRequestedOrientation()!=ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED)
            setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED);
        muted=false;
        // A detached view can retain the decoder bitmap, socket objects and old keyboard.
        dialog=null;
        header=inputBar=null;
        menu=null;
        keyboard=null;
        stats=cover=speaker=rotate=orientation=expand=mode=info=type=mic=guide=orb=null;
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
        main.addView(text("拖动虚拟鼠标移动指针，点左、中、右键。\n轻点画面定位，拖动平移，双指缩放。\n点悬浮球可转横屏、开麦或切换触控。",14,SLATE,false));
        space(main,18);
        main.addView(text("仅在可信 Wi-Fi 下使用   ·   "+ShareUpdate.installedVersion(this),12,SLATE,false));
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
        paused=live=hasAudio=false;
        voiceRoute=0;
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        root.removeAllViews();
        LinearLayout page=column(); page.setBackgroundColor(INK); root.addView(page);
        LinearLayout bar=row(); header=bar; pad(bar,10,4);
        LinearLayout title=column();
        TextView name=text(peer.name,14,WHITE,true); single(name); title.addView(name);
        stats=text("正在连接…",11,MINT,false); single(stats); title.addView(stats);
        bar.addView(title,grow(-2));
        rotate=button("",MINT,0xff244353,this::rotateScreen);
        bar.addView(rotate,box(60,40)); space(bar,6);
        bar.addView(button("全屏",MINT,0xff244353,()->setFull(true)),box(60,40));
        space(bar,6);
        bar.addView(button("断开",0xffffc6bb,0xff472f32,this::disconnect),box(60,40));
        page.addView(bar,box(-1,52));
        FrameLayout frame=new FrameLayout(this);
        page.addView(frame,new LinearLayout.LayoutParams(-1,0,1));
        RemoteView screen=new RemoteView(this);
        frame.addView(screen);
        cover=text("正在连接电脑…",16,WHITE,true); cover.setGravity(Gravity.CENTER);
        cover.setBackgroundColor(0xff0a1922); cover.setClickable(true);
        frame.addView(cover);
        session=new Session(discovery,peer,screen,balanced,withSound,new Session.Listener() {
            void ui(Runnable work) { runOnUiThread(()->{ if (session!=null && session.screen==screen) work.run(); }); }
            public void status(String value) { ui(()->{ stats.setText(value); if (menu.isShown()) refreshMenu(); }); }
            public void sound(boolean ok) { ui(()->{ hasAudio=ok; refreshMenu(); }); }
            public void cursor(int id,boolean text) { ui(()->{
                if (id!=query || paused || !active || menu.isShown() || !hasWindowFocus()) return;
                if (text) input(); else hideInput();
            }); }
            public void microphone(int route,boolean enabled,String problem) { ui(()->{
                voiceRoute=route;
                live=enabled;
                refreshMenu();
                if (!problem.isEmpty()) toast(problem);
            }); }
            public void paused(boolean wait) { ui(()->{
                paused=wait;
                screen.pause(wait);
                if (wait) hideInput();
                cover.setText("连接已保持\n请在电脑上处理授权或返回桌面");
                cover.setVisibility(wait?View.VISIBLE:View.GONE);
                refreshMenu();
            }); }
            public void ended(String reason) { ui(()->{
                hideInput();
                session=null;
                pendingMic=null;
                if (dialog!=null) dialog.dismiss();
                home();
                if (active) {
                    discovery.idle();
                    if (!reason.isEmpty()) toast(reason);
                }
            }); }
        });
        screen.bind(session);
        screen.onFirstFrame=()->{
            if (session!=null && session.screen==screen && !paused) {
                cover.setVisibility(View.GONE);
                refreshMenu();
            }
        };
        screen.onCancelClick=()->query++;
        screen.onLeftClick=()->{
            int id=++query;
            // Give the foreground application time to update its cursor after mouse-up.
            screen.postDelayed(()->{
                if (session!=null && session.screen==screen && query==id)
                    session.send(Session.CURSOR_QUERY,id,0,0);
            },95);
        };
        LinearLayout strip=row(); inputBar=strip; pad(strip,8,2);
        keyboard=new KeyboardBridge(this,session,this::hideInput);
        strip.addView(keyboard,grow(40));
        strip.addView(button("退格",WHITE,0xff244353,()->session.key(8)),box(60,40)); space(strip,5);
        strip.addView(button("回车",MINT,0xff244353,()->session.key(13)),box(60,40)); space(strip,5);
        strip.addView(button("收起",MINT,0xff244353,this::hideInput),box(60,40));
        strip.setVisibility(View.GONE);
        page.addView(strip,box(-1,44));
        setupTools(frame,screen,peer.name);
        setFull(true);
        session.start();
    }

    private TextView option(LinearLayout line,String title,Runnable action) {
        TextView t=button(title,WHITE,0xff274655,()->{
            closeMenu();
            if (session!=null) action.run();
        });
        pad(t,2,0);
        t.setTextSize(13);
        if (line.getChildCount()>0) space(line,6);
        line.addView(t,grow(43));
        return t;
    }

    private void setupTools(FrameLayout frame,RemoteView screen,String name) {
        menu=new FrameLayout(this);
        menu.setBackgroundColor(0x52030f19);
        menu.setOnClickListener(v->closeMenu());
        menu.setVisibility(View.GONE);
        frame.addView(menu);
        ScrollView scroll=new ScrollView(this);
        scroll.setBackground(round(0xfa122835,20)); scroll.setVerticalScrollBarEnabled(false);
        scroll.setElevation(dp(6));
        LinearLayout panel=column(); pad(panel,12,12);
        scroll.addView(panel);
        FrameLayout.LayoutParams p=new FrameLayout.LayoutParams(dp(308),-2,Gravity.END|Gravity.CENTER_VERTICAL);
        p.setMargins(dp(8),dp(8),dp(8),dp(8));
        menu.addView(scroll,p);
        LinearLayout heading=row(); pad(heading,3,0);
        TextView computer=text(name,15,WHITE,true); single(computer);
        heading.addView(computer,grow(29));
        info=text("",11,MINT,false); single(info); heading.addView(info);
        panel.addView(heading); space(panel,8);
        LinearLayout line=row(); panel.addView(line);
        mode=option(line,"",screen::toggleMode);
        orientation=option(line,"",this::rotateScreen);
        expand=option(line,"",()->setFull(!full));
        space(panel,6); line=row(); panel.addView(line);
        type=option(line,"键盘",this::input);
        option(line,"放大 / 还原",screen::enlarge);
        option(line,"适应窗口",screen::fit);
        space(panel,6); line=row(); panel.addView(line);
        speaker=option(line,"电脑声音",()->{
            muted=session.toggleSound();
            toast(muted?"已静音":"已打开电脑声音");
        });
        mic=option(line,"麦克风",this::toggleMic);
        space(panel,10); line=row(); panel.addView(line);
        option(line,"Esc",()->session.key(27)); option(line,"Tab",()->session.key(9));
        option(line,"退格",()->session.key(8)); option(line,"回车",()->session.key(13));
        space(panel,6); line=row(); panel.addView(line);
        option(line,"复制",()->chord(67)); option(line,"粘贴",()->chord(86));
        TextView leave=option(line,"断开连接",this::disconnect);
        leave.setTextColor(0xffffbbb4); buttonStyle(leave,0xff54333a);
        space(panel,10);
        guide=text("",12,0xffbed7de,false);
        pad(guide,4,0); panel.addView(guide);

        orb=button("•••",MINT,INK,this::openMenu);
        orb.setContentDescription("快捷操作，拖动可移动悬浮球");
        pad(orb,0,0); orb.setTextSize(18); orb.setElevation(dp(6));
        frame.addView(orb,new FrameLayout.LayoutParams(dp(48),dp(48)));
        frame.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->{
            if (session==null || session.screen!=screen) return;
            placeOrb();
            int width=Math.max(1,Math.min(dp(308),r-l-dp(16)));
            p.gravity=(orbX>.5f?Gravity.END:Gravity.START)|Gravity.CENTER_VERTICAL;
            if (p.width!=width) { p.width=width; scroll.requestLayout(); }
        });
        orb.setOnTouchListener(new View.OnTouchListener(){
            float x,y,left,top;
            boolean drag;
            final int slop=ViewConfiguration.get(MainActivity.this).getScaledTouchSlop();
            public boolean onTouch(View v,MotionEvent e) {
                float dx=e.getRawX()-x,dy=e.getRawY()-y;
                switch (e.getActionMasked()) {
                    case MotionEvent.ACTION_DOWN:
                        x=e.getRawX(); y=e.getRawY(); left=v.getX(); top=v.getY(); drag=false; break;
                    case MotionEvent.ACTION_MOVE:
                        if (Math.hypot(dx,dy)>slop) drag=true;
                        if (drag) {
                            orbX=Math.max(0,Math.min(1,(left+dx-dp(8))/Math.max(1,frame.getWidth()-dp(64))));
                            orbY=Math.max(0,Math.min(1,(top+dy-dp(8))/Math.max(1,frame.getHeight()-dp(64))));
                            placeOrb();
                        }
                        break;
                    case MotionEvent.ACTION_UP:
                        if (drag) {
                            orbX=orbX>.5f?1:0; placeOrb();
                            p.gravity=(orbX>.5f?Gravity.END:Gravity.START)|Gravity.CENTER_VERTICAL;
                            scroll.requestLayout();
                        } else v.performClick();
                }
                return true;
            }
        });
    }
    private void placeOrb() {
        View frame=(View)orb.getParent();
        if (frame==null) return;
        orb.setX(dp(8)+orbX*Math.max(0,frame.getWidth()-dp(64)));
        orb.setY(dp(8)+orbY*Math.max(0,frame.getHeight()-dp(64)));
    }
    private void openMenu() {
        if (session==null) return;
        hideInput();
        session.screen.cancelTouch();
        refreshMenu();
        orb.setVisibility(View.GONE);
        menu.setVisibility(View.VISIBLE);
    }
    private void closeMenu() {
        menu.setVisibility(View.GONE);
        orb.setVisibility(View.VISIBLE);
    }
    private void refreshMenu() {
        if (session==null) return;
        boolean mouse=session.screen.mouseMode();
        info.setText(stats.getText());
        mode.setText(mouse?"切换触控":"虚拟鼠标");
        guide.setText(mouse?"轻点画面定位，拖动画面平移视角。\n拖动鼠标移动指针，长按左键后可拖拽。":
                "轻点左键，长按右键，单指拖拽。\n双指滚动或缩放，放大后双指平移。");
        rotate.setText(landscape()?"竖屏":"横屏");
        orientation.setText(landscape()?"转为竖屏":"转为横屏");
        expand.setText(full?"退出全屏":"进入全屏");
        speaker.setText(!hasAudio?"声音未连接":muted?"打开电脑声音":"静音电脑声音");
        speaker.setEnabled(hasAudio); speaker.setAlpha(hasAudio?1f:.5f);
        boolean ready=!paused && cover.getVisibility()==View.GONE;
        type.setEnabled(ready);
        mic.setEnabled(live || ready && voiceRoute!=0);
        mic.setAlpha(mic.isEnabled()?1f:.55f);
        mic.setText(live?"关闭麦克风":voiceRoute==1?"麦克风 · 应用":voiceRoute==2?"麦克风 · 外放":"麦克风不可用");
        buttonStyle(mic,live?0xffa23343:0xff007663);
        orb.setText(live?"麦":"•••");
        GradientDrawable bg=round(live?0xffa23343:0xe6122835,24);
        bg.setStroke(dp(2),live?0xffffb6b6:MINT);
        orb.setTextColor(live?WHITE:MINT); orb.setBackground(bg);
    }
    private void rotateScreen() {
        setRequestedOrientation(landscape()?ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT:
                ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE);
    }
    private void toggleMic() {
        if (live) { session.microphone(false); return; }
        if (voiceRoute==0) return;
        Session current=session;
        int target=voiceRoute;
        dialog=new AlertDialog.Builder(this).setTitle(target==1?"发送麦克风到电脑应用":"在被控电脑外放麦克风")
                .setMessage(target==1?"在被控电脑的应用里选择 CABLE Output 作为麦克风。":"电脑没有检测到 VB-CABLE。开启后，附近的人能听到你的声音，电脑声音回传会暂停。")
                .setNegativeButton("取消",null).setPositiveButton("开启",(d,w)->{
                    if (!active || session!=current || paused || target!=voiceRoute) return;
                    if (checkSelfPermission(Manifest.permission.RECORD_AUDIO)==PackageManager.PERMISSION_GRANTED)
                        current.microphone(true);
                    else {
                        pendingMic=current;
                        requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO},7);
                    }
                }).show();
    }
    @Override public void onRequestPermissionsResult(int code,String[] permissions,int[] results) {
        super.onRequestPermissionsResult(code,permissions,results);
        if (code!=7) return;
        Session pending=pendingMic; pendingMic=null;
        if (pending==null || pending!=session || !active || paused || voiceRoute==0) return;
        if (results.length>0 && results[0]==PackageManager.PERMISSION_GRANTED) pending.microphone(true);
        else toast("未授予录音权限，麦克风保持关闭");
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
        systemBars(full);
        refreshMenu();
    }
    private void chord(int key) {
        session.send(Session.KEY_DOWN,17,0,0); session.key(key); session.send(Session.KEY_UP,17,0,0);
    }
    private void input() {
        if (paused || session==null) return;
        query++;
        inputBar.setVisibility(View.VISIBLE);
        session.screen.typing(true);
        keyboard.showKeyboard();
    }
    private void hideInput() {
        query++;
        if (inputBar==null || inputBar.getVisibility()!=View.VISIBLE) return;
        keyboard.hideKeyboard();
        if (session!=null) session.screen.typing(false);
        inputBar.setVisibility(View.GONE);
        systemBars(full);
    }
    private void toast(String s) { Toast.makeText(this,s,Toast.LENGTH_SHORT).show(); }
    private void disconnect() {
        if (session!=null) session.finish("已断开连接");
    }
    @Override public void onBackPressed() {
        if (session==null) super.onBackPressed();
        else if (inputBar.isShown()) hideInput();
        else if (menu.isShown()) closeMenu();
        else if (full) setFull(false);
        else disconnect();
    }
}
