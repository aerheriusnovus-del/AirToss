package com.airtoss.android.shizuku;

import android.os.ParcelFileDescriptor;

interface IShizukuAudioService {
    ParcelFileDescriptor startCapture(int sampleRate, int channels);
    void stopCapture();
    boolean isCapturing();
    void destroy();
}
