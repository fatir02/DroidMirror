import android.content.ClipData;
import android.os.IBinder;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyEvent;
import android.view.MotionEvent;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.PrintWriter;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;

/** Runs under ADB's shell user and exchanges text clipboard values over standard I/O. */
public final class AndroidBridge {
    private static final String PACKAGE = "com.android.shell";
    private static Object clipboard;
    private static Method getPrimaryClip;
    private static Method setPrimaryClip;
    private static Object inputManager;
    private static Method injectInputEvent;
    private static long touchDownTime;
    private static boolean touchActive;

    private static void initialize() throws Exception {
        Class<?> serviceManager = Class.forName("android.os.ServiceManager");
        IBinder binder = (IBinder) serviceManager.getMethod("getService", String.class).invoke(null, "clipboard");
        Class<?> stub = Class.forName("android.content.IClipboard$Stub");
        clipboard = stub.getMethod("asInterface", IBinder.class).invoke(null, binder);
        Class<?> type = clipboard.getClass();
        getPrimaryClip = type.getMethod("getPrimaryClip", String.class, String.class, int.class, int.class);
        setPrimaryClip = type.getMethod("setPrimaryClip", ClipData.class, String.class, String.class, int.class, int.class);
        IBinder inputBinder = (IBinder) serviceManager.getMethod("getService", String.class).invoke(null, "input");
        Class<?> inputStub = Class.forName("android.hardware.input.IInputManager$Stub");
        inputManager = inputStub.getMethod("asInterface", IBinder.class).invoke(null, inputBinder);
        injectInputEvent = inputManager.getClass().getMethod("injectInputEvent", InputEvent.class, int.class);
    }

    private static String getText() throws Exception {
        ClipData clip = (ClipData) getPrimaryClip.invoke(clipboard, PACKAGE, null, 0, 0);
        if (clip == null || clip.getItemCount() == 0 || clip.getItemAt(0).getText() == null) return null;
        byte[] bytes = clip.getItemAt(0).getText().toString().getBytes(StandardCharsets.UTF_8);
        return Base64.encodeToString(bytes, Base64.NO_WRAP);
    }

    private static void setText(String encoded) throws Exception {
        String text = new String(Base64.decode(encoded, Base64.NO_WRAP), StandardCharsets.UTF_8);
        ClipData clip = ClipData.newPlainText("DroidMirror", text);
        setPrimaryClip.invoke(clipboard, clip, PACKAGE, null, 0, 0);
    }

    private static boolean inject(InputEvent event) throws Exception {
        try { return (Boolean) injectInputEvent.invoke(inputManager, event, 0); }
        finally { if (event instanceof MotionEvent) ((MotionEvent) event).recycle(); }
    }

    private static boolean touch(String action, int x, int y) throws Exception {
        long now = SystemClock.uptimeMillis();
        int motionAction;
        if (action.equals("DOWN")) {
            touchDownTime = now;
            touchActive = true;
            motionAction = MotionEvent.ACTION_DOWN;
        } else if (action.equals("MOVE") && touchActive) {
            motionAction = MotionEvent.ACTION_MOVE;
        } else if (action.equals("UP") && touchActive) {
            motionAction = MotionEvent.ACTION_UP;
            touchActive = false;
        } else return false;
        MotionEvent event = MotionEvent.obtain(touchDownTime, now, motionAction, x, y, 0);
        event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
        return inject(event);
    }

    private static boolean key(int keyCode) throws Exception {
        long now = SystemClock.uptimeMillis();
        KeyEvent down = new KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0);
        KeyEvent up = new KeyEvent(now, now, KeyEvent.ACTION_UP, keyCode, 0);
        return inject(down) && inject(up);
    }

    public static void main(String[] args) {
        PrintWriter output = new PrintWriter(System.out, true);
        try {
            initialize();
            BufferedReader input = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
            output.println("READY");
            String line;
            while ((line = input.readLine()) != null) {
                try {
                    if (line.equals("GET")) {
                        String text = getText();
                        output.println(text == null ? "NONE" : "CLIP " + text);
                    }
                    else if (line.startsWith("SET ")) { setText(line.substring(4)); output.println("OK"); }
                    else if (line.startsWith("TOUCH ")) {
                        String[] parts = line.split(" ");
                        if (parts.length != 4 || !touch(parts[1], Integer.parseInt(parts[2]), Integer.parseInt(parts[3])))
                            System.err.println("Touch injection was rejected");
                    }
                    else if (line.startsWith("KEY ")) output.println(key(Integer.parseInt(line.substring(4))) ? "OK" : "ERR key-rejected");
                    else if (line.equals("QUIT")) break;
                    else output.println("ERR unknown-command");
                } catch (Exception exception) {
                    if (line.startsWith("TOUCH ")) System.err.println("Touch injection failed: " + exception);
                    else output.println("ERR bridge-command-failed");
                }
            }
        } catch (Exception exception) { output.println("ERR bridge-start-failed"); }
    }
}
