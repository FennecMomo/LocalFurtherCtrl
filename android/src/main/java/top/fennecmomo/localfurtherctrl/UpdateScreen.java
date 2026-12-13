package top.fennecmomo.localfurtherctrl;

import android.app.*;
import android.content.*;
import android.content.pm.PackageInstaller;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import android.view.*;
import android.widget.*;
import java.io.*;
import java.lang.ref.WeakReference;
import java.util.concurrent.*;
import org.json.JSONObject;

final class UpdateScreen {
    private static final int SETTINGS=201, CONFIRM=202;
    private static final int INK=0xff122835, MINT=0xff80e6d0;
    private final Activity activity;
    private final Runnable admitted;
    private final ExecutorService worker=Executors.newSingleThreadExecutor();
    private final ShareUpdate service;
    private final TextView title, detail;
    private final ProgressBar bar;
    private final Button retry;
    private boolean visible, busy, ready, awaitingSettings;
    private volatile boolean closed;
    private File apk;
    private String requiredVersion;
    private int installId=-1;
    private Intent confirmation;

    UpdateScreen(Activity activity,FrameLayout root,Runnable admitted) {
        this.activity=activity; this.admitted=admitted;
        service=new ShareUpdate(activity,(label,n)->ui(()->status(label,n)));
        UpdateResult.current=new WeakReference<>(this);
        ScrollView scroll=new ScrollView(activity);
        scroll.setFillViewport(true);
        root.addView(scroll);
        LinearLayout page=new LinearLayout(activity);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setGravity(Gravity.CENTER);
        page.setPadding(dp(26),dp(16),dp(26),dp(16));
        scroll.addView(page);
        LinearLayout panel=new LinearLayout(activity);
        panel.setOrientation(LinearLayout.VERTICAL);
        panel.setGravity(Gravity.CENTER_HORIZONTAL);
        panel.addView(text("LocalFurtherCtrl",20,Color.WHITE,true),-1,dp(36));
        panel.addView(text("Android   ·   "+service.current,13,MINT,false),-1,dp(26));
        title=text("",21,Color.WHITE,true);
        panel.addView(title,-1,dp(70));
        bar=new ProgressBar(activity,null,android.R.attr.progressBarStyleHorizontal);
        bar.setIndeterminateTintList(android.content.res.ColorStateList.valueOf(MINT));
        bar.setProgressTintList(android.content.res.ColorStateList.valueOf(MINT));
        panel.addView(bar,-1,dp(10));
        detail=text("",14,0xffc1d6df,false);
        detail.setMinHeight(dp(76));
        panel.addView(detail,-1,-2);
        LinearLayout buttons=new LinearLayout(activity);
        buttons.setGravity(Gravity.CENTER);
        retry=button("重试",MINT,INK,this::start);
        buttons.addView(button("退出",0xff274655,Color.WHITE,activity::finish),dp(110),dp(46));
        buttons.addView(retry,dp(110),dp(46));
        ((LinearLayout.LayoutParams)retry.getLayoutParams()).leftMargin=dp(12);
        panel.addView(buttons,-1,dp(50));
        page.addView(panel,Math.min(dp(420),activity.getResources().getDisplayMetrics().widthPixels-dp(52)),-2);
    }
    private int dp(int value) { return Math.round(value*activity.getResources().getDisplayMetrics().density); }
    private TextView text(String s,int size,int color,boolean bold) {
        TextView t=new TextView(activity);
        t.setGravity(Gravity.CENTER); t.setText(s); t.setTextColor(color); t.setTextSize(size);
        if (bold) t.setTypeface(Typeface.DEFAULT_BOLD);
        return t;
    }
    private Button button(String s,int bg,int fg,Runnable action) {
        Button b=new Button(activity);
        GradientDrawable shape=new GradientDrawable(); shape.setCornerRadius(dp(14)); shape.setColor(bg);
        b.setText(s); b.setTextColor(fg); b.setBackground(shape);
        b.setOnClickListener(v->action.run());
        return b;
    }
    private void ui(Runnable action) {
        activity.runOnUiThread(()->{ if (!closed && !activity.isFinishing()) action.run(); });
    }
    private void status(String label,int percent) {
        title.setText(label+(percent<0?"":"   "+percent+"%"));
        bar.setIndeterminate(percent<0);
        if (percent>=0) bar.setProgress(percent);
    }
    private void failed(String message) {
        busy=false;
        status("更新未完成",0);
        title.setText(requiredVersion==null?"检查未完成":"需要安装 "+requiredVersion+" 版");
        retry.setVisibility(View.VISIBLE);
        detail.setText(message);
    }

    void start() {
        if (busy || closed) return;
        busy=true;
        retry.setVisibility(View.GONE);
        status("正在检查新版本",-1);
        detail.setText("正在连接 share.fennecmomo.top");
        worker.execute(()->{
            try {
                JSONObject m=service.required();
                if (m==null) {
                    ui(()->{ ready=true; if (visible) admitted.run(); });
                    return;
                }
                String version=m.getString("version");
                ui(()->{
                    requiredVersion=version;
                    detail.setText("发现 "+version+" 版，安装完成后才能进入。");
                });
                File packageFile=service.prepare(m);
                ui(()->{ apk=packageFile; if (visible) install(); });
            } catch (SecurityException ex) {
                ui(()->failed("安装包签名或版本不符，请联系发布者。"));
            } catch (Exception ex) {
                ui(()->failed("请检查网络和可用空间后重试。\n已下载的部分会保留。"));
            }
        });
    }

    void resume() {
        visible=true;
        if (ready) admitted.run();
        else if (confirmation!=null) confirm();
        else if (apk!=null && busy && installId<0 && !awaitingSettings) install();
    }
    void pause() { visible=false; }
    void close() {
        closed=true;
        if (UpdateResult.current.get()==this) UpdateResult.current.clear();
        service.cancel();
        worker.shutdownNow();
    }

    private void install() {
        if (!activity.getPackageManager().canRequestPackageInstalls()) {
            status("需要允许安装更新",100);
            detail.setText("请为 LocalFurtherCtrl 允许安装应用，然后返回。");
            try {
                awaitingSettings=true;
                activity.startActivityForResult(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:"+activity.getPackageName())),SETTINGS);
            } catch (RuntimeException e) {
                awaitingSettings=false;
                failed("请在系统设置中允许本应用安装更新，然后重试。");
            }
            return;
        }
        status("正在准备安装",100);
        detail.setText("请在系统安装窗口中确认更新。");
        File verified=apk;
        apk=null;
        PackageInstaller installer=activity.getPackageManager().getPackageInstaller();
        worker.execute(()->{
            int sessionId=-1;
            try {
                PackageInstaller.SessionParams params=new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
                params.setAppPackageName(activity.getPackageName());
                params.setSize(verified.length());
                if (Build.VERSION.SDK_INT>=31) params.setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED);
                sessionId=installer.createSession(params);
                try (PackageInstaller.Session session=installer.openSession(sessionId)) {
                    try (InputStream in=new FileInputStream(verified);
                         OutputStream out=session.openWrite("base.apk",0,verified.length())) {
                        byte[] buffer=new byte[65536];
                        for (int n;(n=in.read(buffer))!=-1;) {
                            if (closed) throw new InterruptedIOException();
                            out.write(buffer,0,n);
                        }
                        session.fsync(out);
                    }
                    if (closed) throw new InterruptedIOException();
                    int id=sessionId;
                    Intent result=new Intent(activity,UpdateResult.class).setAction("lfc.install."+id);
                    int flags=PendingIntent.FLAG_UPDATE_CURRENT | (Build.VERSION.SDK_INT>=31?PendingIntent.FLAG_MUTABLE:0);
                    PendingIntent callback=PendingIntent.getBroadcast(activity,id,result,flags);
                    ui(()->installId=id);
                    session.commit(callback.getIntentSender());
                }
            } catch (Exception e) {
                if (sessionId>=0) try { installer.abandonSession(sessionId); } catch (Exception ignored) { }
                ui(()->{ installId=-1; failed("系统未能启动安装，请检查存储空间后重试。"); });
            }
        });
    }

    void result(Intent data) {
        if (closed || installId<0 || !("lfc.install."+installId).equals(data.getAction())) return;
        int code=data.getIntExtra(PackageInstaller.EXTRA_STATUS,PackageInstaller.STATUS_FAILURE);
        if (code==PackageInstaller.STATUS_PENDING_USER_ACTION) {
            confirmation=data.getParcelableExtra(Intent.EXTRA_INTENT);
            if (visible) confirm();
        } else {
            installId=-1;
            if (code==PackageInstaller.STATUS_SUCCESS) activity.finish();
            else failed("新版尚未安装，点重试再次启动安装。");
        }
    }
    private void confirm() {
        Intent dialog=confirmation;
        confirmation=null;
        try { activity.startActivityForResult(dialog,CONFIRM); }
        catch (RuntimeException e) { installId=-1; failed("无法打开系统安装窗口，请重试。"); }
    }
    void returned(int request) {
        if (request==SETTINGS) {
            awaitingSettings=false;
            if (!activity.getPackageManager().canRequestPackageInstalls()) failed("尚未允许安装，请授权后重试。");
            else if (visible && busy && apk!=null) install();
        } else if (request==CONFIRM && installId>=0) {
            // The confirmation activity can return before the installer has finished.
            status("正在等待系统安装",100);
        }
    }
}
