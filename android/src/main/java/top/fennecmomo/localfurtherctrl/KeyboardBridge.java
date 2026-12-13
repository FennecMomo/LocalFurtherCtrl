package top.fennecmomo.localfurtherctrl;

import android.content.Context;
import android.text.*;
import android.view.*;
import android.view.inputmethod.*;
import android.widget.TextView;

// Only keep the IME's draft locally. Never mirror remote field contents.
final class KeyboardBridge extends TextView {
    private final Session session;
    private final Runnable dismiss;
    private Bridge connection;
    private boolean active;

    KeyboardBridge(Context ctx, Session session, Runnable dismiss) {
        super(ctx);
        this.session=session;
        this.dismiss=dismiss;
        setFocusableInTouchMode(true);
        setSingleLine();
        setTextColor(0xffffffff);
        setTextSize(14);
        setHintTextColor(0xff9ebbc5);
        setHint("输入法确认后直接输入电脑");
        setGravity(Gravity.CENTER_VERTICAL);
    }
    void showKeyboard() {
        active=true;
        requestFocus();
        post(()->{
            if (active && hasFocus()) getContext().getSystemService(InputMethodManager.class)
                    .showSoftInput(this,InputMethodManager.SHOW_IMPLICIT);
        });
    }
    void hideKeyboard() {
        active=false;
        connection=null;
        setText("");
        clearFocus();
        getContext().getSystemService(InputMethodManager.class).hideSoftInputFromWindow(getWindowToken(),0);
    }
    public boolean onKeyPreIme(int code, KeyEvent e) {
        if (code==KeyEvent.KEYCODE_BACK && e.getAction()==KeyEvent.ACTION_UP) {
            dismiss.run(); return true;
        }
        return super.onKeyPreIme(code,e);
    }
    public boolean onCheckIsTextEditor() { return true; }
    public InputConnection onCreateInputConnection(EditorInfo out) {
        out.inputType=InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS;
        out.imeOptions=EditorInfo.IME_FLAG_NO_EXTRACT_UI|EditorInfo.IME_FLAG_NO_FULLSCREEN
                |EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING|EditorInfo.IME_ACTION_NONE;
        out.initialSelStart=out.initialSelEnd=0;
        return connection=new Bridge();
    }
    public boolean onKeyDown(int code,KeyEvent e) {
        if (!active) return false;
        if (code==KeyEvent.KEYCODE_DEL) session.key(8);
        else if (code==KeyEvent.KEYCODE_ENTER) session.key(13);
        else if (code==KeyEvent.KEYCODE_TAB) session.key(9);
        else if (e.getUnicodeChar()>31 && Character.isValidCodePoint(e.getUnicodeChar()))
            session.text(new String(Character.toChars(e.getUnicodeChar())));
        else return super.onKeyDown(code,e);
        return true;
    }
    private final class Bridge extends BaseInputConnection {
        Bridge() { super(KeyboardBridge.this,true); }
        private boolean valid() { return active && connection==this; }
        private void preview(String draft) {
            setText(draft);
            getContext().getSystemService(InputMethodManager.class).updateSelection(
                    KeyboardBridge.this,draft.length(),draft.length(),draft.isEmpty()?-1:0,draft.isEmpty()?-1:draft.length());
        }
        public boolean setComposingText(CharSequence draft,int cursor) {
            if (!valid()) return false;
            super.setComposingText(draft,cursor);
            preview(draft.toString());
            return true;
        }
        public boolean commitText(CharSequence value,int cursor) {
            if (!valid()) return false;
            String text=value.toString();
            getEditable().clear();
            super.finishComposingText();
            preview("");
            session.text(text);
            return true;
        }
        public boolean finishComposingText() {
            return valid() && commitText(getEditable(),1);
        }
        public boolean deleteSurroundingText(int before,int after) {
            if (!valid()) return false;
            Editable draft=getEditable();
            if (draft.length()>0) {
                int start=Math.max(0,draft.length()-Math.max(0,before));
                if (start>0 && start<draft.length() && Character.isLowSurrogate(draft.charAt(start))) start--;
                return setComposingText(draft.subSequence(0,start).toString(),1);
            }
            for (int i=0;i<Math.min(64,before);i++) session.key(8);
            for (int i=0;i<Math.min(64,after);i++) session.key(46);
            return true;
        }
        public boolean deleteSurroundingTextInCodePoints(int before,int after) {
            return deleteSurroundingText(before,after);
        }
        public boolean sendKeyEvent(KeyEvent e) {
            if (!valid()) return false;
            if (e.getAction()==KeyEvent.ACTION_DOWN && e.getKeyCode()==KeyEvent.KEYCODE_DEL)
                return deleteSurroundingText(1,0);
            return e.getAction()!=KeyEvent.ACTION_DOWN || onKeyDown(e.getKeyCode(),e);
        }
        public boolean performEditorAction(int action) {
            if (!valid()) return false;
            finishComposingText();
            session.key(13);
            return true;
        }
    }
}
