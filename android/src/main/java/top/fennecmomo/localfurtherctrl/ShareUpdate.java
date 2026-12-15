package top.fennecmomo.localfurtherctrl;

import android.content.*;
import android.content.pm.*;
import org.json.*;
import java.nio.charset.StandardCharsets;
import java.io.*;
import java.net.*;
import java.security.*;
import java.util.Arrays;
import java.util.zip.GZIPInputStream;

final class ShareUpdate {
    private static final String ORIGIN="https://share.fennecmomo.top";
    private static final String PROJECT="localfurtherctrl", PREFIX="/api/updates/"+PROJECT+"/";
    private static final int LIMIT=256*1024*1024;
    interface Progress { void show(String title,int percent); }
    private final File dir, original;
    private final Context context;
    private final SharedPreferences preferences;
    private final Progress progress;
    final String current;
    volatile boolean cancelled;
    private volatile HttpURLConnection connection;
    private volatile Thread receiver;

    ShareUpdate(Context ctx,Progress progress) {
        context=ctx.getApplicationContext();
        dir=new File(context.getNoBackupFilesDir(),"updates");
        original=new File(context.getApplicationInfo().sourceDir);
        preferences=context.getSharedPreferences("updates-stable",Context.MODE_PRIVATE);
        current=installedVersion(context);
        this.progress=progress;
    }

    static String installedVersion(Context context) {
        try { return context.getPackageManager().getPackageInfo(context.getPackageName(),0).versionName; }
        catch (PackageManager.NameNotFoundException impossible) { throw new AssertionError(impossible); }
    }

    void cancel() {
        cancelled=true;
        Thread t=receiver;
        if (t!=null) t.interrupt();
        HttpURLConnection c=connection;
        if (c!=null) c.disconnect();
    }
    private void check() throws InterruptedIOException {
        if (cancelled || Thread.currentThread().isInterrupted()) throw new InterruptedIOException();
    }
    private HttpURLConnection connect(String path,int timeout) throws IOException {
        check();
        HttpURLConnection c=(HttpURLConnection)new URL(ORIGIN+path).openConnection();
        connection=c;
        c.setConnectTimeout(timeout);
        c.setReadTimeout(timeout);
        c.setUseCaches(false);
        c.setInstanceFollowRedirects(false);
        c.setRequestProperty("Accept-Encoding","identity");
        return c;
    }
    private JSONObject json(String path,JSONObject body,int timeout) throws IOException,JSONException {
        HttpURLConnection c=connect(path,timeout);
        try {
            c.setRequestProperty("Cache-Control","no-cache");
            if (body!=null) {
                byte[] bytes=body.toString().getBytes(StandardCharsets.UTF_8);
                c.setRequestMethod("POST");
                c.setRequestProperty("Content-Type","application/json");
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(bytes.length);
                try (OutputStream out=c.getOutputStream()) { out.write(bytes); }
            }
            int status=c.getResponseCode();
            if (status==404) return null;
            if (status!=200) throw new IOException();
            try (InputStream in=c.getInputStream(); ByteArrayOutputStream out=new ByteArrayOutputStream()) {
                byte[] bytes=new byte[4096];
                for (int n;(n=in.read(bytes))!=-1;) {
                    check();
                    if (out.size()+n>65536) throw new IOException();
                    out.write(bytes,0,n);
                }
                return new JSONObject(out.toString("UTF-8"));
            }
        } finally { c.disconnect(); connection=null; }
    }
    private static String version(JSONObject m) throws JSONException {
        String v=m.getString("version");
        if (m.getInt("schemaVersion")!=1 || !PROJECT.equals(m.getString("project"))
                || !"android".equals(m.getString("platform")) || !"stable".equals(m.getString("channel"))
                || !v.matches("(0|[1-9][0-9]{0,8})(\\.(0|[1-9][0-9]{0,8})){2}"))
            throw new JSONException("更新清单不匹配");
        return v;
    }
    private static int compare(String a,String b) {
        String[] x=a.split("\\."), y=b.split("\\.");
        for (int i=0;i<3;i++) {
            int diff=Integer.compare(Integer.parseInt(x[i]),Integer.parseInt(y[i]));
            if (diff!=0) return diff;
        }
        return 0;
    }

    // The only offline admission is when no newer version has ever been
    // required, or the installed APK has already reached that version.
    JSONObject required() throws IOException,JSONException {
        String stored=preferences.getString("required",null);
        JSONObject pending=stored==null?null:new JSONObject(stored);
        if (pending!=null && compare(version(pending),current)<=0) {
            JSONObject old=pending.optJSONObject("full");
            if (valid(old,"full")) part(old).delete();
            preferences.edit().remove("required").commit();
            pending=null;
        }
        JSONObject m;
        try { m=json(PREFIX+"android/stable/latest.json",null,4000); }
        catch (IOException | JSONException e) { check(); return pending; }
        if (m==null) return pending;
        String v=version(m);
        if (compare(v,current)<=0 || (pending!=null && compare(v,version(pending))<0)) return pending;
        if (!preferences.edit().putString("required",m.toString()).commit()) throw new IOException();
        return m;
    }
    private static boolean valid(JSONObject item,String kind) {
        return item!=null && item.optLong("size")>0 && item.optLong("size")<=LIMIT
                && item.optString("sha256").matches("[a-f0-9]{64}")
                && item.optString("url").matches(PREFIX+"releases/[a-zA-Z0-9_-]{1,96}/"+kind);
    }
    private File part(JSONObject item) { return new File(dir,item.optString("sha256")+".apk"); }

    private String sha(File file) throws IOException {
        MessageDigest digest;
        try { digest=MessageDigest.getInstance("SHA-256"); }
        catch (NoSuchAlgorithmException impossible) { throw new AssertionError(impossible); }
        byte[] bytes=new byte[65536];
        try (FileInputStream in=new FileInputStream(file)) {
            for (int n;(n=in.read(bytes))!=-1;) { check(); digest.update(bytes,0,n); }
        }
        StringBuilder s=new StringBuilder();
        for (byte b:digest.digest()) s.append(Integer.toHexString(256+(b&255)).substring(1));
        return s.toString();
    }
    private boolean matches(File file,JSONObject item) throws IOException {
        return file.length()==item.optLong("size") && sha(file).equals(item.optString("sha256"));
    }
    private boolean mirror(JSONObject item,String title,File target,long offset) throws IOException {
        long size=item.optLong("size");
        try {
            JSONObject status=json("/api/relay/status",null,1800);
            if (status==null || !status.optBoolean("online")) return false;
            check();
            receiver=Thread.currentThread();
            try (SharePeer p=new SharePeer()) {
                check();
                String offer=p.offer(context);
                check();
                String[] parts=item.getString("url").split("/");
                JSONObject request=new JSONObject().put("slug",PROJECT)
                        .put("release",parts[parts.length-2]).put("part",parts[parts.length-1])
                        .put("hash",item.getString("sha256")).put("offset",offset).put("offer",offer);
                JSONObject reply=json("/api/relay/update",request,6800);
                if (reply==null || !reply.optString("answer").startsWith("v=0")) return false;
                check();
                if (target.length()!=offset) return false;
                try (OutputStream out=new FileOutputStream(target,true)) {
                    p.answer(reply.getString("answer"));
                    int timeout=5000,last=-1;
                    while (true) {
                        byte[] bytes=p.read(timeout);
                        check();
                        if (bytes==null) break;
                        if (bytes.length==0 || offset+bytes.length>size) return false;
                        out.write(bytes);
                        offset+=bytes.length;
                        timeout=15000;
                        int percent=(int)(offset*100/size);
                        if (percent!=last) progress.show(title,last=percent);
                    }
                }
                if (offset!=size || !matches(target,item)) return false;
                check();
                p.verified();
                return true;
            }
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
            throw new InterruptedIOException();
        } catch (IOException | JSONException | RuntimeException | LinkageError ex) {
            check();
            return false;
        } finally { receiver=null; }
    }

    private File download(JSONObject item,String title) throws IOException {
        File target=part(item);
        long size=item.optLong("size"), offset=target.length();
        check();
        if (offset>=size) {
            if (matches(target,item)) return target;
            if (!target.delete()) throw new IOException();
            offset=0;
        }
        if (mirror(item,title,target,offset)) return target;
        check();
        offset=target.length();
        if (offset>=size) {
            if (matches(target,item)) return target;
            if (!target.delete()) throw new IOException();
            offset=0;
        }
        while (true) {
            check();
            boolean resumed=downloadHttps(item,title,target,offset);
            check();
            if (matches(target,item)) return target;
            if (!target.delete() || !resumed) throw new IOException();
            offset=0;
        }
    }

    private boolean downloadHttps(JSONObject item,String title,File target,long offset) throws IOException {
        long size=item.optLong("size");
        boolean resumed=false;
        progress.show(title,(int)(offset*100/size));
        HttpURLConnection c=connect(item.optString("url"),20000);
        try {
            if (offset>0) c.setRequestProperty("Range","bytes="+offset+"-");
            int status=c.getResponseCode();
            if (status==200) offset=0;
            else if (status!=206 || !("bytes "+offset+"-"+(size-1)+"/"+size).equals(c.getHeaderField("Content-Range")))
                throw new IOException();
            resumed=offset>0;
            check();
            try (InputStream in=c.getInputStream(); OutputStream out=new FileOutputStream(target,resumed)) {
                byte[] data=new byte[65536];
                int last=-1;
                for (int n;(n=in.read(data))!=-1;) {
                    check();
                    if (offset+n>size) throw new IOException();
                    out.write(data,0,n);
                    offset+=n;
                    int percent=(int)(offset*100/size);
                    if (percent!=last) progress.show(title,last=percent);
                }
            }
        } finally { c.disconnect(); connection=null; }
        if (target.length()<size) throw new EOFException();
        return resumed;
    }

    private void apply(File patch,File result,long size) throws IOException {
        try (RandomAccessFile base=new RandomAccessFile(original,"r");
             DataInputStream gzip=new DataInputStream(new GZIPInputStream(new FileInputStream(patch)));
             OutputStream out=new FileOutputStream(result)) {
            if (gzip.readInt()!=0x46414431) throw new IOException();
            byte[] data=new byte[65536];
            long written=0;
            for (;;) {
                int op=gzip.readUnsignedByte();
                if (op==0) break;
                if (op!=1 && op!=2) throw new IOException();
                long from=op==1?Long.reverseBytes(gzip.readLong()):0;
                int len=Integer.reverseBytes(gzip.readInt());
                if (len<=0 || len>size-written || from<0 || (op==1 && from>base.length()-len))
                    throw new IOException();
                if (op==1) base.seek(from);
                while (len>0) {
                    check();
                    int n=Math.min(len,data.length);
                    if (op==1) base.readFully(data,0,n); else gzip.readFully(data,0,n);
                    out.write(data,0,n);
                    len-=n; written+=n;
                }
            }
            if (written!=size || gzip.read()!=-1) throw new IOException();
        }
    }

    File prepare(JSONObject m) throws Exception {
        if (!dir.isDirectory() && !dir.mkdirs()) throw new IOException();
        try (RandomAccessFile guard=new RandomAccessFile(new File(dir,"prepare.lock"),"rw");
             java.nio.channels.FileLock lock=guard.getChannel().tryLock()) {
            if (lock==null) throw new IOException("Update in progress");
            return prepareLocked(m);
        }
    }

    private File prepareLocked(JSONObject m) throws Exception {
        check();
        JSONObject full=m.getJSONObject("full");
        if (!valid(full,"full")) throw new IOException();
        File file=part(full);
        JSONArray patches=m.optJSONArray("deltas");
        if (!matches(file,full) && patches!=null) for (int i=0;i<patches.length();i++) {
            JSONObject d=patches.optJSONObject(i);
            if (!valid(d,"delta") || !"fad1".equals(d.optString("algorithm"))
                    || !current.equals(d.optString("fromVersion")) || d.optLong("size")>=full.optLong("size")
                    || !sha(original).equals(d.optString("baseSha256"))) continue;
            File temp=File.createTempFile("merge-",".tmp",dir);
            try {
                File patch=download(d,"正在下载差分补丁");
                progress.show("正在合并并校验更新",-1);
                apply(patch,temp,full.optLong("size"));
                if (!matches(temp,full) || !temp.renameTo(file)) throw new IOException();
                patch.delete();
            } catch (IOException e) {
                check();
                progress.show("补丁不可用，改为下载完整包",-1);
            } finally { temp.delete(); }
            break;
        }
        file=download(full,"正在下载完整安装包");
        check();
        progress.show("正在验证应用签名",-1);
        PackageManager pm=context.getPackageManager();
        PackageInfo installed=pm.getPackageInfo(context.getPackageName(),PackageManager.GET_SIGNATURES);
        PackageInfo next=pm.getPackageArchiveInfo(file.getPath(),PackageManager.GET_SIGNATURES);
        if (next==null || !installed.packageName.equals(next.packageName) || next.versionCode<=installed.versionCode
                || !version(m).equals(next.versionName) || next.signatures==null || next.signatures.length!=1
                || !Arrays.equals(next.signatures,installed.signatures)) throw new SecurityException();
        return file;
    }
}
