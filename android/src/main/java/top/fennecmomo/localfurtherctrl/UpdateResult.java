package top.fennecmomo.localfurtherctrl;

import android.content.*;
import java.lang.ref.WeakReference;

// Explicit, non-exported target for the system installer. A killed process
// starts from the persisted requirement on the next launch.
public final class UpdateResult extends BroadcastReceiver {
    static WeakReference<UpdateScreen> current=new WeakReference<>(null);

    @Override public void onReceive(Context context,Intent intent) {
        UpdateScreen update=current.get();
        if (update!=null) update.result(intent);
    }
}
