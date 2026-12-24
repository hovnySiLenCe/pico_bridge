package com.picobridge.record;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.os.Build;
import android.util.Log;

/**
 * What the headset's own screen recorder is doing. It broadcasts ACTION_RECORD when a recording
 * starts (action_type 0) and when it ends or is broken off (1, 2), whoever started it. Read by
 * ScreenRecorder.cs.
 */
public class ScreenRecordReceiver extends BroadcastReceiver {
    private static final String ACTION = "pvr.intent.action.ACTION_RECORD";
    private static ScreenRecordReceiver instance;

    public static volatile int events;  // broadcasts so far
    public static volatile boolean recording;
    public static volatile String filePath = "";

    public static synchronized void register(Context context) {
        if (instance != null)
            return;
        ScreenRecordReceiver receiver = new ScreenRecordReceiver();
        IntentFilter filter = new IntentFilter(ACTION);
        Context app = context.getApplicationContext();
        if (Build.VERSION.SDK_INT >= 33)
            app.registerReceiver(receiver, filter, Context.RECEIVER_EXPORTED);  // sent by the system's recorder
        else
            app.registerReceiver(receiver, filter);
        instance = receiver;
    }

    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null || !ACTION.equals(intent.getAction()))
            return;
        int type = intent.getIntExtra("action_type", -1);
        if (type < 0)
            return;
        String path = intent.getStringExtra("file_path");
        recording = type == 0;
        if (path != null && !path.isEmpty())
            filePath = path;
        events++;
        Log.i("PicoBridge", "screen recorder: " + (recording ? "started " : "ended (" + type + ") ") + filePath);
    }
}
