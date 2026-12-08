package org.avatarstar.android;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.Rect;
import android.graphics.RectF;
import android.text.Editable;
import android.text.InputFilter;
import android.text.TextWatcher;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.widget.EditText;

import java.util.HashMap;
import java.util.Map;
import android.text.Layout;
import android.text.StaticLayout;
import android.text.TextPaint;

/** Android renderer for the controls emitted by AvatarStar's login Lua. */
final class SceneView extends ViewGroup {
    private ScriptUi.Scene scene;
    private final CocosSurface cocos;
    private boolean cocosDirty = true;
    private Bitmap shadowBitmap;
    private final android.util.LruCache<Object, Bitmap> rasterLayers = new android.util.LruCache<>(12 * 1024 * 1024) {
        @Override protected int sizeOf(Object key, Bitmap bitmap) { return bitmap.getByteCount(); }
    };
    private record LayerKey(Object content, float width, float height, int pixelWidth, int pixelHeight) {}
    private record TextKey(String text, String alignment, boolean wrap, Bitmap icon, float iconSpacing,
                           int color, float fontSize, float left, float top, float right, float bottom) {}
    private record WidgetLayer(String kind, String params, Bitmap image, int color) {}
    interface InputHandler { void dispatch(String operation, int widget, String value); }
    private final InputHandler input;
    private final TextPaint paint = new TextPaint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final Map<Integer, View> controls = new HashMap<>();
    private Map<Integer, ScriptUi.Widget> interactive = new HashMap<>();
    private final Path minimapPath = new Path();
    private final Rect source = new Rect();
    private final RectF target = new RectF();
    private static final int[] HUE_COLORS = {Color.RED, Color.YELLOW, Color.GREEN, Color.CYAN,
            Color.BLUE, Color.MAGENTA, Color.RED};
    private final float[] pickerHsv = new float[3];
    private final android.graphics.RadialGradient workshopShadow = new android.graphics.RadialGradient(0, 0, 1,
            new int[]{0x68612c20, 0x2c612c20, 0x00612c20}, null, android.graphics.Shader.TileMode.CLAMP);
    private float scale = 1f;
    private boolean updating;
    private boolean blocked;
    private int keyboardMovement, stickMovement, sentMovement;
    private boolean jumpPressed, firePressed, battleControlsVisible;

    SceneView(Context context, InputHandler input) { this(context, input, false); }

    SceneView(Context context, InputHandler input, boolean useCocos) {
        super(context);
        this.input = input;
        cocos = useCocos && CocosSurface.available() ? new CocosSurface(context) : null;
        if (cocos != null) addView(cocos, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT));
        setWillNotDraw(false);
        setFocusableInTouchMode(true);
        setMotionEventSplittingEnabled(true);
    }

    void pauseRendering() { if (cocos != null) cocos.onPause(); }
    void resumeRendering() { if (cocos != null) cocos.onResume(); }

    boolean isLogin() { return scene != null && scene.phase().equals("login"); }

    void present(ScriptUi.Scene next) {
        boolean bindingsChanged = scene != null && !scene.battleKeys().equals(next.battleKeys());
        boolean layoutChanged = scene == null || scene.width() != next.width() || scene.height() != next.height();
        scene = next;
        battleControlsVisible = next.widgets().stream().anyMatch(w -> w.kind().equals("BattleStick") && w.enabled());
        if (!battleControlsVisible) releaseBattleInput();
        else if (bindingsChanged && keyboardMovement != 0) {
            keyboardMovement = 0;
            sendBattleInput(android.os.SystemClock.uptimeMillis());
        }
        updating = true;
        var previousTargets = interactive;
        interactive = new HashMap<>();
        for (ScriptUi.Widget widget : next.widgets()) {
            if (widget.w() <= 0 || widget.h() <= 0) continue;
            if (widget.kind().equals("Textbox") || widget.click() || widget.pointer() != 0
                    || widget.kind().equals("ModalControl") || isBattleControl(widget)) {
                interactive.put(widget.id(), widget);
                if (!layoutChanged && !sameBounds(widget, previousTargets.get(widget.id()))) layoutChanged = true;
            }
        }
        for (var iterator = controls.entrySet().iterator(); iterator.hasNext();) {
            var control = iterator.next();
            if (!interactive.containsKey(control.getKey())) {
                if (control.getValue() instanceof BattleControl battleControl) {
                    battleControl.endTouch(android.os.SystemClock.uptimeMillis());
                }
                removeView(control.getValue());
                iterator.remove();
                layoutChanged = true;
            }
        }
        for (ScriptUi.Widget widget : next.widgets()) {
            if (!interactive.containsKey(widget.id())) continue;
            View view = controls.get(widget.id());
            if (view == null) {
                view = switch (widget.kind()) {
                    case "Textbox" -> textbox(widget);
                    case "BattleStick", "BattleJump", "BattleFire", "BattleReload", "BattleFlight" -> new BattleControl(widget);
                    default -> widget.name().equals("battle_camera_touch") ? new BattleCamera(widget.id()) : touchTarget(widget);
                };
                controls.put(widget.id(), view);
                addView(view);
            }
            boolean enabled = widget.enabled() && !blocked;
            if (!enabled && view instanceof BattleControl battleControl) {
                battleControl.endTouch(android.os.SystemClock.uptimeMillis());
            }
            view.setEnabled(enabled);
            if (view instanceof EditText edit) {
                if (!edit.getText().toString().equals(widget.text())) edit.setText(widget.text());
                edit.setTextColor(widget.textColor());
            } else {
                view.setContentDescription(widget.kind().equals("ColorPicker") ? "颜色选择"
                        : switch (widget.kind()) {
                            case "BattleStick" -> "移动摇杆";
                            case "BattleJump" -> "跳跃";
                            case "BattleFire" -> "开火";
                            case "BattleReload", "BattleFlight" -> {
                                if (!android.text.TextUtils.equals(widget.text(), view.getContentDescription())) {
                                    view.invalidate();
                                }
                                yield widget.text();
                            }
                            default -> widget.text().isEmpty() ? widget.name() : widget.text();
                        });
            }
        }
        int index = cocos == null ? 0 : 1;
        for (ScriptUi.Widget widget : next.widgets()) {
            View view = controls.get(widget.id());
            if (view != null && getChildAt(index++) != view) {
                bringChildToFrontInOrder(next);
                break;
            }
        }
        updating = false;
        cocosDirty = true;
        if (layoutChanged) requestLayout();
        invalidate();
    }

    private static boolean sameBounds(ScriptUi.Widget widget, ScriptUi.Widget previous) {
        return previous != null && widget.x() == previous.x() && widget.y() == previous.y()
                && widget.w() == previous.w() && widget.h() == previous.h() && widget.fontSize() == previous.fontSize();
    }

    private void bringChildToFrontInOrder(ScriptUi.Scene next) {
        for (ScriptUi.Widget widget : next.widgets()) {
            View view = controls.get(widget.id());
            if (view != null) bringChildToFront(view);
        }
    }

    private static boolean isBattleControl(ScriptUi.Widget widget) {
        return widget.kind().equals("BattleStick") || widget.kind().equals("BattleJump") || widget.kind().equals("BattleFire")
                || widget.kind().equals("BattleReload") || widget.kind().equals("BattleFlight");
    }

    static int androidKeyCode(String keyName) {
        // PDE's key names follow DirectInput. Android uses KEYCODE names.
        String name = switch (keyName) {
            case "UP", "DOWN", "LEFT", "RIGHT" -> "DPAD_" + keyName;
            case "LCONTROL" -> "CTRL_LEFT";
            case "RCONTROL" -> "CTRL_RIGHT";
            case "LMENU" -> "ALT_LEFT";
            case "RMENU" -> "ALT_RIGHT";
            case "LSHIFT" -> "SHIFT_LEFT";
            case "RSHIFT" -> "SHIFT_RIGHT";
            case "RETURN" -> "ENTER";
            default -> keyName;
        };
        return KeyEvent.keyCodeFromString("KEYCODE_" + name);
    }

    boolean dispatchBattleKey(KeyEvent event) {
        if (!battleControlsVisible || blocked) return false;
        int key = scene.battleKeys().getOrDefault(event.getKeyCode(), 0);
        if (key == 0) return false;
        if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) keyboardMovement |= key;
        if (event.getAction() == KeyEvent.ACTION_UP) keyboardMovement &= ~key;
        sendBattleInput(event.getEventTime());
        return true;
    }

    void releaseBattleInput() {
        boolean hadInput = keyboardMovement != 0 || stickMovement != 0 || jumpPressed || firePressed || sentMovement != 0;
        keyboardMovement = stickMovement = sentMovement = 0;
        jumpPressed = firePressed = false;
        for (View view : controls.values()) {
            if (view instanceof BattleControl control) hadInput |= control.resetTouch();
            else if (view instanceof BattleCamera camera) camera.cancelTouch();
        }
        if (hadInput || battleControlsVisible) input.dispatch("battle_input", -1, null);
    }

    private void sendBattleInput(long eventTime) {
        int next = keyboardMovement | stickMovement | (jumpPressed ? BattleMotion.JUMP : 0)
                | (firePressed ? BattleMotion.FIRE : 0);
        if (next == sentMovement) return;
        sentMovement = next;
        input.dispatch("battle_input", next, Long.toString(eventTime));
    }

    private final class BattleCamera extends View {
        private final int widgetId;
        private int pointerId = -1;
        private float lastX, lastY;

        BattleCamera(int widgetId) {
            super(SceneView.this.getContext());
            this.widgetId = widgetId;
        }

        void cancelTouch() {
            if (pointerId == -1) return;
            pointerId = -1;
            input.dispatch("pointer_cancel", widgetId, null);
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            int index = event.getActionIndex();
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN -> {
                    if (!isEnabled()) return false;
                    pointerId = event.getPointerId(index);
                    send("pointer_down", event, index);
                }
                case MotionEvent.ACTION_MOVE -> {
                    index = event.findPointerIndex(pointerId);
                    if (index >= 0 && isEnabled()) send("battle_camera_move", event, index);
                }
                case MotionEvent.ACTION_UP, MotionEvent.ACTION_POINTER_UP -> {
                    if (event.getPointerId(index) == pointerId) {
                        pointerId = -1;
                        send("pointer_up", event, index);
                    }
                }
                case MotionEvent.ACTION_CANCEL -> cancelTouch();
                default -> { }
            }
            return true;
        }

        private void send(String operation, MotionEvent event, int index) {
            float x = event.getX(index) / scale, y = event.getY(index) / scale;
            if (operation.equals("battle_camera_move") && x == lastX && y == lastY) return;
            lastX = x;
            lastY = y;
            input.dispatch(operation, widgetId, x + "," + y);
        }
    }

    private final class BattleControl extends View {
        private final boolean stick, fire, actionButton;
        private final int widgetId;
        private final Paint ink = new Paint(Paint.ANTI_ALIAS_FLAG);
        private float knobX, knobY;
        private int pointer = -1;

        BattleControl(ScriptUi.Widget widget) {
            super(SceneView.this.getContext());
            widgetId = widget.id();
            stick = widget.kind().equals("BattleStick");
            fire = widget.kind().equals("BattleFire");
            actionButton = widget.kind().equals("BattleReload") || widget.kind().equals("BattleFlight");
            if (actionButton) setOnClickListener(ignored -> input.dispatch("battle_click", widgetId, null));
        }

        boolean resetTouch() {
            boolean wasActive = pointer != -1;
            pointer = -1;
            knobX = knobY = 0;
            if (wasActive) invalidate();
            return wasActive;
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            int index = event.getActionIndex();
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN -> {
                    if (!isEnabled()) return true;
                    getParent().requestDisallowInterceptTouchEvent(true);
                    pointer = event.getPointerId(index);
                    updateTouch(event, index);
                }
                case MotionEvent.ACTION_MOVE -> {
                    index = event.findPointerIndex(pointer);
                    if (index >= 0) updateTouch(event, index);
                    else endTouch(event.getEventTime());
                }
                case MotionEvent.ACTION_POINTER_UP, MotionEvent.ACTION_UP -> {
                    if (event.getPointerId(index) == pointer) {
                        if (actionButton && isEnabled() && event.getX(index) >= 0 && event.getX(index) < getWidth()
                                && event.getY(index) >= 0 && event.getY(index) < getHeight()) performClick();
                        endTouch(event.getEventTime());
                    }
                }
                case MotionEvent.ACTION_CANCEL -> endTouch(event.getEventTime());
                default -> { }
            }
            return true;
        }

        private void endTouch(long eventTime) {
            if (!resetTouch()) return;
            if (actionButton) return;
            if (stick) stickMovement = 0;
            else if (fire) firePressed = false;
            else jumpPressed = false;
            sendBattleInput(eventTime);
        }

        private void updateTouch(MotionEvent event, int index) {
            if (stick) {
                float travel = getWidth() * .33f;
                float x = (event.getX(index) - getWidth() / 2f) / travel;
                float y = (event.getY(index) - getHeight() / 2f) / travel;
                float distance = (float) Math.hypot(x, y);
                knobX = x / Math.max(1, distance);
                knobY = y / Math.max(1, distance);
                stickMovement = 0;
                if (distance >= .24f) {
                    if (Math.abs(x) >= .4142f * Math.abs(y)) stickMovement |= x < 0 ? BattleMotion.LEFT : BattleMotion.RIGHT;
                    if (Math.abs(y) >= .4142f * Math.abs(x)) stickMovement |= y < 0 ? BattleMotion.FORWARD : BattleMotion.BACK;
                }
            } else if (fire) firePressed = true;
            else if (!actionButton) jumpPressed = true;
            if (!actionButton) sendBattleInput(event.getEventTime());
            invalidate();
        }

        @Override protected void onDraw(Canvas canvas) {
            float x = getWidth() / 2f, y = getHeight() / 2f;
            float r = Math.min(x, y) * .94f;
            ink.setStyle(Paint.Style.FILL);
            if (fire) ink.setColor(pointer >= 0 ? 0xcc8d442c : 0x996a3a28);
            else ink.setColor(pointer >= 0 ? 0x82353730 : 0x66313435);
            canvas.drawCircle(x, y, r, ink);
            ink.setStyle(Paint.Style.STROKE);
            ink.setStrokeWidth(r * .04f);
            ink.setColor(pointer >= 0 ? 0xfff5d483 : 0x9cffffff);
            canvas.drawCircle(x, y, r, ink);
            ink.setStyle(Paint.Style.FILL);
            if (stick) {
                ink.setColor(pointer >= 0 ? 0xddebc778 : 0xb7e8ebe9);
                canvas.drawCircle(x + knobX * x * .66f, y + knobY * x * .66f, r * .29f, ink);
            } else {
                ink.setColor(Color.WHITE);
                ink.setTextAlign(Paint.Align.CENTER);
                var widget = interactive.get(widgetId);
                String text = actionButton && widget != null ? widget.text() : fire ? "开火" : "跳跃";
                ink.setTextSize(r * (text.length() > 2 ? .39f : .48f));
                canvas.drawText(text, x, y - (ink.ascent() + ink.descent()) / 2f, ink);
            }
        }
    }

    private View touchTarget(ScriptUi.Widget widget) {
        View view = new View(getContext()) {
            private float downX, downY;
            private long lastMove, lastTap;
            private boolean dragging, rightClick;
            private String position;
            private final Runnable longPress = () -> {
                if (dragging) return;
                rightClick = true;
                send("pointer_right");
            };

            @Override public CharSequence getAccessibilityClassName() { return "android.widget.Button"; }

            @Override public boolean onTouchEvent(android.view.MotionEvent event) {
                ScriptUi.Widget current = interactive.get(widget.id());
                if (current == null) {
                    removeCallbacks(longPress);
                    if (event.getActionMasked() == android.view.MotionEvent.ACTION_CANCEL && widget.pointer() != 0) {
                        send("pointer_cancel");
                    }
                    return false;
                }
                int flags = current.pointer();
                position = (current.x() + scene.width() / 2f + event.getX() / scale) + "," +
                        (current.y() + scene.height() / 2f + event.getY() / scale);
                boolean hasRightClick = (flags & 8) != 0;
                long now = event.getEventTime();
                switch (event.getActionMasked()) {
                    case android.view.MotionEvent.ACTION_DOWN -> {
                        if (!isEnabled()) return true;
                        downX = event.getX();
                        downY = event.getY();
                        dragging = false;
                        rightClick = false;
                        if (hasRightClick && event.isButtonPressed(android.view.MotionEvent.BUTTON_SECONDARY)) {
                            rightClick = true;
                            send("pointer_right");
                        } else if (hasRightClick) {
                            postDelayed(longPress, android.view.ViewConfiguration.getLongPressTimeout());
                        } else if ((flags & 1) != 0) send("pointer_down");
                    }
                    case android.view.MotionEvent.ACTION_MOVE -> {
                        if (rightClick) return true;
                        float dx = event.getX() - downX, dy = event.getY() - downY;
                        int slop = android.view.ViewConfiguration.get(getContext()).getScaledTouchSlop();
                        if (!dragging && dx * dx + dy * dy > slop * slop) {
                            removeCallbacks(longPress);
                            dragging = true;
                            if (hasRightClick && (flags & 1) != 0) send("pointer_down");
                        }
                        if (dragging && (flags & 4) != 0 && now - lastMove >= 45) {
                            lastMove = now;
                            send("pointer_move");
                        }
                    }
                    case android.view.MotionEvent.ACTION_UP -> {
                        removeCallbacks(longPress);
                        if (!rightClick) {
                            if (hasRightClick && !dragging && (flags & 1) != 0) send("pointer_down");
                            if ((flags & 2) != 0) send("pointer_up");
                            if (!dragging && event.getX() >= 0 && event.getX() < getWidth()
                                    && event.getY() >= 0 && event.getY() < getHeight()) {
                                if ((flags & 16) != 0 && lastTap > 0 && now - lastTap <= android.view.ViewConfiguration.getDoubleTapTimeout()) {
                                    send("pointer_double");
                                    lastTap = 0;
                                } else {
                                    lastTap = now;
                                    if (current.click()) performClick();
                                }
                            }
                        }
                    }
                    case android.view.MotionEvent.ACTION_CANCEL -> {
                        removeCallbacks(longPress);
                        if ((flags & 3) != 0 && !rightClick && (!hasRightClick || dragging)) send("pointer_cancel");
                    }
                    default -> { }
                }
                return true;
            }

            private void send(String operation) {
                input.dispatch(operation, widget.id(), position);
            }
        };
        view.setOnClickListener(ignored -> {
            var current = interactive.get(widget.id());
            if (current != null && current.click() && ignored.isEnabled()) {
                input.dispatch(current.name().startsWith("battle_slot_") ? "battle_click" : "click", widget.id(), null);
            }
        });
        if (widget.kind().equals("ModalControl") && !widget.click()) {
            view.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        }
        return view;
    }

    private EditText textbox(ScriptUi.Widget widget) {
        EditText edit = new EditText(getContext());
        edit.setSingleLine();
        edit.setBackgroundColor(Color.TRANSPARENT);
        edit.setGravity(Gravity.CENTER_VERTICAL);
        edit.setInputType(InputType.TYPE_CLASS_TEXT | (widget.password()
                ? InputType.TYPE_TEXT_VARIATION_PASSWORD : InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS));
        edit.setSaveEnabled(false);
        if (android.os.Build.VERSION.SDK_INT >= 26) edit.setImportantForAutofill(IMPORTANT_FOR_AUTOFILL_NO);
        edit.setFilters(new InputFilter[]{new InputFilter.LengthFilter(Math.max(1, widget.maxLength()))});
        edit.setContentDescription(widget.name());
        edit.setImeOptions(EditorInfo.IME_ACTION_DONE | EditorInfo.IME_FLAG_NO_EXTRACT_UI);
        edit.setOnEditorActionListener((view, action, event) -> {
            if (action != EditorInfo.IME_ACTION_DONE) return false;
            var current = interactive.get(widget.id());
            if (current != null && current.enter()) input.dispatch("enter", widget.id(), null);
            return false;
        });
        edit.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                if (!updating) input.dispatch("input", widget.id(), s.toString());
            }
            @Override public void afterTextChanged(Editable s) {}
        });
        return edit;
    }

    void setInputBlocked(boolean blocked) {
        this.blocked = blocked;
        if (blocked && battleControlsVisible) releaseBattleInput();
        for (var control : controls.entrySet()) {
            control.getValue().setEnabled(!blocked && interactive.get(control.getKey()).enabled());
        }
    }

    @Override protected void onSizeChanged(int width, int height, int oldWidth, int oldHeight) {
        super.onSizeChanged(width, height, oldWidth, oldHeight);
        cocosDirty = true;
        if (width > 0 && height > 0) input.dispatch("viewport", 0, width + "," + height);
    }

    @Override protected void onMeasure(int widthSpec, int heightSpec) {
        int width = MeasureSpec.getSize(widthSpec);
        int height = MeasureSpec.getSize(heightSpec);
        setMeasuredDimension(width, height);
        if (cocos != null) cocos.measure(MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY),
                MeasureSpec.makeMeasureSpec(height, MeasureSpec.EXACTLY));
        if (scene == null) return;
        scale = Math.max(0.001f, Math.min(width / scene.width(), height / scene.height()));
        for (var entry : controls.entrySet()) {
            View view = entry.getValue();
            ScriptUi.Widget w = interactive.get(entry.getKey());
            if (view instanceof EditText edit) {
                edit.setTextSize(TypedValue.COMPLEX_UNIT_PX, w.fontSize() * scale);
                edit.setPadding(Math.round(8 * scale), 0, Math.round(8 * scale), 0);
            }
            view.measure(MeasureSpec.makeMeasureSpec(Math.max(0, Math.round(w.w() * scale)), MeasureSpec.EXACTLY),
                    MeasureSpec.makeMeasureSpec(Math.max(0, Math.round(w.h() * scale)), MeasureSpec.EXACTLY));
        }
    }

    @Override protected void onLayout(boolean changed, int left, int top, int right, int bottom) {
        if (cocos != null) cocos.layout(0, 0, right - left, bottom - top);
        for (var entry : controls.entrySet()) {
            View view = entry.getValue();
            ScriptUi.Widget w = interactive.get(entry.getKey());
            int x = Math.round(getWidth() / 2f + w.x() * scale);
            int y = Math.round(getHeight() / 2f + w.y() * scale);
            view.layout(x, y, x + view.getMeasuredWidth(), y + view.getMeasuredHeight());
        }
    }

    @Override protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        if (cocos == null || !canvas.isHardwareAccelerated()) {
            drawScene(canvas);
        } else if (cocosDirty && getWidth() > 0 && getHeight() > 0) {
            cocosDirty = false;
            var frame = new CocosCanvas(cocos::textureId, getWidth(), getHeight());
            drawScene(frame);
            cocos.present(frame.frame());
        }
    }

    void drawScene(Canvas canvas) {
        canvas.drawColor(Color.BLACK);
        if (scene == null) return;
        Bitmap background = scene.backdrop();
        if (canvas instanceof CocosCanvas target && scene.world() != null) {
            target.battleBackdrop(scene.world());
        } else if (background != null) {
            float cover = Math.max((float) getWidth() / background.getWidth(), (float) getHeight() / background.getHeight());
            float w = background.getWidth() * cover, h = background.getHeight() * cover;
            float x = (getWidth() - w) / 2, y = (getHeight() - h) / 2;
            target.set(x, y, x + w, y + h);
            paint.setColor(Color.WHITE);
            canvas.drawBitmap(background, null, target, paint);
        }
        canvas.save();
        canvas.translate(getWidth() / 2f, getHeight() / 2f);
        canvas.scale(scale, scale);
        boolean previewDrawn = false;
        for (ScriptUi.Widget widget : scene.widgets()) {
            if (widget.w() <= 0 || widget.h() <= 0) continue;
            if (!previewDrawn && widget.name().equals("select_root")) {
                drawPreview(canvas);
                previewDrawn = true;
            }
            if (widget.kind().equals("MatchMinimap")) {
                drawMinimap(canvas, widget);
                continue;
            }
            if (widget.kind().equals("ColorSwatch") || widget.kind().equals("ColorPicker")) {
                drawColorControlBase(canvas, widget);
            } else drawSkin(canvas, widget);
            if (widget.staticPreview() != null) drawStaticCard(canvas, widget);
            else if (!widget.preview().isEmpty()) drawCard(canvas, widget);
            if (widget.kind().equals("ColorPicker")) drawColorPicker(canvas, widget);
            else if (widget.kind().equals("ColorSwatch")) drawSwatch(canvas, widget);
            else if (!widget.kind().equals("Textbox") && !isBattleControl(widget)
                    && (!widget.text().isEmpty() || widget.icon() != null)) drawText(canvas, widget);
        }
        canvas.restore();
    }

    private void drawRasterLayer(CocosCanvas target, ScriptUi.Widget widget, Object content,
                                 java.util.function.Consumer<Canvas> draw) {
        float density = Math.min(scale, Math.min(1600f / widget.w(), 1600f / widget.h()));
        int width = Math.max(1, (int) Math.ceil(widget.w() * density));
        int height = Math.max(1, (int) Math.ceil(widget.h() * density));
        var key = new LayerKey(content, widget.w(), widget.h(), width, height);
        Bitmap image = rasterLayers.get(key);
        if (image == null) {
            image = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
            var raster = new Canvas(image);
            raster.scale(width / widget.w(), height / widget.h());
            raster.translate(-widget.x(), -widget.y());
            draw.accept(raster);
            rasterLayers.put(key, image);
        }
        target.layer(image, widget.x(), widget.y(), widget.w(), widget.h());
    }

    private void drawMinimap(Canvas canvas, ScriptUi.Widget widget) {
        if (canvas instanceof CocosCanvas target) {
            drawRasterLayer(target, widget, new WidgetLayer(widget.kind(), widget.text(), widget.bitmap(), 0),
                    raster -> drawMinimap(raster, widget));
            return;
        }
        Bitmap map = widget.bitmap();
        if (map == null) return;
        float size = Math.min(widget.w(), widget.h());
        float cx = widget.x() + widget.w() / 2, cy = widget.y() + widget.h() / 2;
        float radius = size * .48f;
        minimapPath.rewind();
        minimapPath.addCircle(cx, cy, radius, Path.Direction.CW);
        canvas.save();
        canvas.clipPath(minimapPath);
        canvas.drawColor(0xcb17191c);
        float fit = size * .94f / Math.max(map.getWidth(), map.getHeight());
        float w = map.getWidth() * fit, h = map.getHeight() * fit;
        target.set(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
        paint.setColor(Color.WHITE);
        canvas.drawBitmap(map, null, target, paint);
        String[] position = widget.text().split(",", -1);
        if (position.length == 3) {
            try {
                float u = Float.parseFloat(position[0]), v = Float.parseFloat(position[1]);
                float heading = Float.parseFloat(position[2]);
                if (Float.isFinite(u) && Float.isFinite(v) && Float.isFinite(heading)) {
                    float x = (u - .5f) * w, y = (v - .5f) * h;
                    float distance = (float) Math.hypot(x, y);
                    float limit = radius - size * .09f;
                    if (distance > limit) { x *= limit / distance; y *= limit / distance; }
                    float marker = size * .057f;
                    canvas.save();
                    canvas.translate(cx + x, cy + y);
                    canvas.rotate((float) Math.toDegrees(heading));
                    minimapPath.rewind();
                    minimapPath.moveTo(0, -marker);
                    minimapPath.lineTo(marker * .7f, marker * .65f);
                    minimapPath.lineTo(0, marker * .34f);
                    minimapPath.lineTo(-marker * .7f, marker * .65f);
                    minimapPath.close();
                    paint.setColor(0xffffca39);
                    canvas.drawPath(minimapPath, paint);
                    canvas.restore();
                }
            } catch (NumberFormatException ignored) { }
        }
        canvas.restore();
    }

    private void drawPreview(Canvas canvas) {
        Bitmap image = scene.preview();
        if (image == null) return;
        float size = scene.height() * 0.79f;
        target.set(-size / 2, -size / 2, size / 2, size / 2);
        paint.setColor(Color.WHITE);
        canvas.drawBitmap(image, null, target, paint);
    }

    private void drawStaticCard(Canvas canvas, ScriptUi.Widget widget) {
        Bitmap image = widget.staticPreview();
        float scale = Math.min(widget.w() / image.getWidth(), widget.h() / image.getHeight()) * .94f;
        float width = image.getWidth() * scale, height = image.getHeight() * scale;
        float x = widget.x() + (widget.w() - width) / 2;
        float y = widget.y() + (widget.h() - height) / 2;
        paint.setColor(Color.WHITE);
        target.set(x, y, x + width, y + height);
        canvas.drawBitmap(image, null, target, paint);
    }

    private void drawCard(Canvas canvas, ScriptUi.Widget widget) {
        if (widget.preview().equals("workshop")) {
            drawWorkshop(canvas, widget);
            return;
        }
        Bitmap image = switch (widget.preview()) {
            case "other" -> scene.otherPreview();
            case "rank" -> scene.rankPreview();
            case "head" -> scene.headPreview();
            default -> scene.preview();
        };
        if (image == null) return;
        paint.setColor(Color.WHITE);
        if (widget.preview().equals("head")) {
            source.set(image.getWidth() * 28 / 100, image.getHeight() * 5 / 100,
                    image.getWidth() * 72 / 100, image.getHeight() * 49 / 100);
            target.set(widget.x(), widget.y(), widget.x() + widget.w(), widget.y() + widget.h());
            canvas.drawBitmap(image, source, target, paint);
        } else {
            boolean shop = widget.preview().equals("shop");
            boolean rank = widget.preview().equals("rank");
            float size = Math.min(widget.w(), widget.h()) * (shop ? 1.43f : rank ? 1.08f : .83f);
            float x = widget.x() + (widget.w() - size) / 2, y = widget.y() + (widget.h() - size) / 2;
            target.set(x, y, x + size, y + size);
            if (shop) {
                canvas.save();
                canvas.clipRect(widget.x(), widget.y(), widget.x() + widget.w(), widget.y() + widget.h());
            }
            canvas.drawBitmap(image, null, target, paint);
            if (shop) canvas.restore();
        }
    }

    private void drawWorkshop(Canvas canvas, ScriptUi.Widget widget) {
        float x = widget.x() + 9, y = widget.y() + 8, width = 716, height = 678;
        canvas.save();
        canvas.clipRect(x, y, x + width, y + height);
        paint.setColor(Color.WHITE);
        if (scene.workshopRoom() != null) {
            target.set(x, y, x + width, y + height);
            canvas.drawBitmap(scene.workshopRoom(), null, target, paint);
        }
        if (scene.preview() != null) {
            if (scene.workshopRoom() != null) {
                canvas.save();
                canvas.translate(x + width * .51f, y + height * .907f);
                canvas.scale(width * .15f, height * .043f);
                if (canvas instanceof CocosCanvas target) {
                    if (shadowBitmap == null) {
                        shadowBitmap = Bitmap.createBitmap(64, 64, Bitmap.Config.ARGB_8888);
                        var shadow = new Canvas(shadowBitmap);
                        shadow.translate(32, 32);
                        shadow.scale(32, 32);
                        paint.setShader(workshopShadow);
                        shadow.drawCircle(0, 0, 1, paint);
                        paint.setShader(null);
                    }
                    target.layer(shadowBitmap, -1, -1, 2, 2);
                } else {
                    paint.setShader(workshopShadow);
                    canvas.drawCircle(0, 0, 1, paint);
                    paint.setShader(null);
                }
                canvas.restore();
            }
            float size = height * .93f;
            float left = x + (width - size) / 2, top = y + (height - size) / 2 + height * .047f;
            target.set(left, top, left + size, top + size);
            canvas.drawBitmap(scene.preview(), null, target, paint);
        }
        canvas.restore();
    }

    private void drawColorControlBase(Canvas canvas, ScriptUi.Widget widget) {
        if (widget.bitmap() == null) return;
        paint.setColor(Color.WHITE);
        target.set(widget.x(), widget.y(), widget.x() + widget.w(), widget.y() + widget.h());
        canvas.drawBitmap(widget.bitmap(), null, target, paint);
    }

    private void drawSwatch(Canvas canvas, ScriptUi.Widget widget) {
        if (canvas instanceof CocosCanvas target) {
            drawRasterLayer(target, widget, new WidgetLayer(widget.kind(), "", null, widget.background()),
                    raster -> drawSwatch(raster, widget));
            return;
        }
        float x = widget.x(), y = widget.y();
        target.set(x + 7, y + 7, x + widget.w() - 7, y + widget.h() - 7);
        paint.setColor(widget.background());
        canvas.drawRoundRect(target, 5, 5, paint);
        paint.setShader(new android.graphics.LinearGradient(x, y, x + widget.w(), y + widget.h(),
                new int[]{0x55ffffff, 0x00000000, 0x77000000}, null, android.graphics.Shader.TileMode.CLAMP));
        canvas.drawRoundRect(target, 5, 5, paint);
        paint.setShader(null);
    }

    private void drawColorPicker(Canvas canvas, ScriptUi.Widget widget) {
        if (canvas instanceof CocosCanvas target) {
            drawRasterLayer(target, widget, new WidgetLayer(widget.kind(), widget.text(), null, widget.background()),
                    raster -> drawColorPicker(raster, widget));
            return;
        }
        canvas.save();
        canvas.translate(widget.x() + 74, widget.y() + 74);
        Color.colorToHSV(widget.background(), pickerHsv);
        float hue = Float.parseFloat(widget.text());
        paint.setColor(Color.WHITE);
        canvas.drawCircle(0, 0, 66, paint);
        canvas.rotate(-120);
        paint.setShader(new android.graphics.SweepGradient(0, 0, HUE_COLORS, null));
        canvas.drawCircle(0, 0, 64, paint);
        paint.setShader(null);
        canvas.rotate(120);
        float sat = pickerHsv[1], value = pickerHsv[2];
        pickerHsv[0] = hue;
        pickerHsv[1] = pickerHsv[2] = 1;
        canvas.drawCircle(0, 0, 52, paint);
        paint.setShader(new android.graphics.LinearGradient(-48, 0, 48, 0,
                Color.WHITE, Color.HSVToColor(pickerHsv), android.graphics.Shader.TileMode.CLAMP));
        canvas.drawCircle(0, 0, 50, paint);
        paint.setShader(new android.graphics.LinearGradient(0, -48, 0, 48,
                Color.TRANSPARENT, Color.BLACK, android.graphics.Shader.TileMode.CLAMP));
        canvas.drawCircle(0, 0, 50, paint);
        paint.setShader(null);
        float x = (sat - .5f) * 96, y = (.5f - value) * 96;
        float factor = 1f / Math.max(1f, (float) Math.hypot(x, y) / 46f);
        paint.setStyle(Paint.Style.STROKE);
        paint.setStrokeWidth(2);
        canvas.drawCircle(x * factor, y * factor, 7, paint);
        paint.setStyle(Paint.Style.FILL);
        canvas.rotate(hue - 120);
        paint.setColor(0xff174e72);
        canvas.drawRoundRect(53, -6, 72, 6, 4, 4, paint);
        paint.setColor(0xff42a7d7);
        canvas.drawRoundRect(55, -4, 70, 4, 3, 3, paint);
        canvas.restore();
    }

    private void drawSkin(Canvas canvas, ScriptUi.Widget w) {
        Bitmap bitmap = w.bitmap();
        if (bitmap == null) {
            // A missing decorative image stays transparent, like an unbound texture.
            if (!w.hasImage() && Color.alpha(w.background()) != 0) {
                paint.setColor(w.background());
                canvas.drawRect(w.x(), w.y(), w.x() + w.w(), w.y() + w.h(), paint);
            }
            return;
        }
        paint.setColor(Color.WHITE);
        paint.setAlpha(Color.alpha(w.background()));
        if (paint.getAlpha() == 0) return;
        float[] border = w.border();
        if (border[0] == 0 && border[1] == 0 && border[2] == 0 && border[3] == 0) {
            target.set(w.x(), w.y(), w.x() + w.w(), w.y() + w.h());
            canvas.drawBitmap(bitmap, null, target, paint);
            return;
        }
        int[] sx = sourceEdges(bitmap.getWidth(), border[0], border[2]);
        int[] sy = sourceEdges(bitmap.getHeight(), border[1], border[3]);
        float[] dx = targetEdges(w.x(), w.w(), sx[1], sx[3] - sx[2]);
        float[] dy = targetEdges(w.y(), w.h(), sy[1], sy[3] - sy[2]);
        // UIRender submits one shared grid. Match its shared pixel edges when drawing the grid as bitmap rectangles.
        snapEdges(dx, getWidth() / 2f);
        snapEdges(dy, getHeight() / 2f);
        paint.setAntiAlias(false);
        for (int row = 0; row < 3; row++) {
            for (int col = 0; col < 3; col++) {
                if (sx[col] == sx[col + 1] || sy[row] == sy[row + 1]
                        || dx[col] == dx[col + 1] || dy[row] == dy[row + 1]) continue;
                source.set(sx[col], sy[row], sx[col + 1], sy[row + 1]);
                target.set(dx[col], dy[row], dx[col + 1], dy[row + 1]);
                canvas.drawBitmap(bitmap, source, target, paint);
            }
        }
        paint.setAntiAlias(true);
    }

    private void snapEdges(float[] positions, float origin) {
        for (int i = 0; i < positions.length; i++) {
            positions[i] = (Math.round(origin + positions[i] * scale) - origin) / scale;
        }
    }

    private static int[] sourceEdges(int extent, float before, float after) {
        float total = Math.max(0, before) + Math.max(0, after);
        float limit = Math.min(1, (extent - 1) / Math.max(1, total));
        int first = Math.round(Math.max(0, before) * limit);
        int last = Math.min(extent - first - 1, Math.round(Math.max(0, after) * limit));
        return new int[]{0, first, extent - last, extent};
    }

    private static float[] targetEdges(float start, float extent, int before, int after) {
        float factor = Math.min(1, extent / Math.max(1, before + after));
        return new float[]{start, start + before * factor, start + extent - after * factor, start + extent};
    }

    private boolean drawAtlasText(Canvas canvas, ScriptUi.Widget widget, float left, float top, float right, float bottom) {
        var font = widget.font();
        int width = 0, height = 0;
        for (int i = 0; i < widget.text().length(); i++) {
            var glyph = font.glyphs().get((int) widget.text().charAt(i));
            if (glyph == null) return false;
            width += glyph.advance();
            height = Math.max(height, glyph.h());
        }
        if (width <= 0 || height <= 0) return false;
        float y = top + (bottom - top - height) / 2f;
        float x = widget.alignment().contains("Right") ? right - width
                : widget.alignment().contains("Center") ? (left + right - width) / 2f : left;
        canvas.save();
        canvas.clipRect(left, top, right, bottom);
        paint.setColor(Color.WHITE);
        for (int i = 0; i < widget.text().length(); i++) {
            var glyph = font.glyphs().get((int) widget.text().charAt(i));
            source.set(glyph.x(), glyph.y(), glyph.x() + glyph.w(), glyph.y() + glyph.h());
            target.set(x, y, x + glyph.w(), y + glyph.h());
            canvas.drawBitmap(font.atlas(), source, target, paint);
            x += glyph.advance();
        }
        canvas.restore();
        return true;
    }

    private void drawText(Canvas canvas, ScriptUi.Widget w) {
        float[] padding = w.padding();
        float left = w.x() + padding[0], top = w.y() + padding[1];
        float right = w.x() + w.w() - padding[2], bottom = w.y() + w.h() - padding[3];
        if (right <= left || bottom <= top) return;
        if (w.font() != null && drawAtlasText(canvas, w, left, top, right, bottom)) return;
        if (canvas instanceof CocosCanvas target) {
            var key = new TextKey(w.text(), w.alignment(), w.wrap(), w.icon(), w.iconTextSpace(),
                    w.textColor(), w.fontSize(), padding[0], padding[1], padding[2], padding[3]);
            drawRasterLayer(target, w, key, raster -> drawText(raster, w));
            return;
        }
        paint.setColor(w.textColor());
        paint.setTextSize(w.fontSize() > 0 ? w.fontSize() : 16);
        paint.setShadowLayer(2, 0, 1, 0xb0000000);
        boolean rightAligned = w.alignment().contains("Right");
        boolean leftAligned = w.alignment().isEmpty() || w.alignment().contains("Left");
        canvas.save();
        canvas.clipRect(w.x(), w.y(), w.x() + w.w(), w.y() + w.h());
        if (w.icon() != null) {
            var icon = w.icon();
            float scale = Math.min(1, (bottom - top) / icon.getHeight());
            float iconWidth = scale * icon.getWidth(), iconHeight = scale * icon.getHeight();
            float textWidth = paint.measureText(w.text());
            float leading = iconWidth + w.iconTextSpace();
            float groupWidth = leading + textWidth;
            float x = rightAligned ? right - groupWidth : leftAligned ? left : (left + right - groupWidth) / 2;
            float y = (top + bottom - iconHeight) / 2;
            target.set(x, y, x + iconWidth, y + iconHeight);
            paint.setAlpha(255);
            canvas.drawBitmap(icon, null, target, paint);
            paint.setColor(w.textColor());
            paint.setTextAlign(Paint.Align.LEFT);
            canvas.drawText(w.text(), x + leading, (top + bottom - paint.ascent() - paint.descent()) / 2, paint);
        } else if (w.wrap() || w.text().indexOf('\n') >= 0) {
            paint.setTextAlign(Paint.Align.LEFT);
            Layout.Alignment alignment = rightAligned ? Layout.Alignment.ALIGN_OPPOSITE
                    : leftAligned ? Layout.Alignment.ALIGN_NORMAL : Layout.Alignment.ALIGN_CENTER;
            StaticLayout layout = StaticLayout.Builder.obtain(w.text(), 0, w.text().length(), paint,
                    Math.max(1, (int) (right - left))).setIncludePad(false).setAlignment(alignment).build();
            canvas.translate(left, top);
            layout.draw(canvas);
        } else {
            float x = rightAligned ? right : leftAligned ? left : (left + right) / 2;
            paint.setTextAlign(rightAligned ? Paint.Align.RIGHT : leftAligned ? Paint.Align.LEFT : Paint.Align.CENTER);
            float baseline = (top + bottom - paint.ascent() - paint.descent()) / 2;
            if (w.alignment().contains("Top")) baseline = top - paint.ascent();
            if (w.alignment().contains("Bottom")) baseline = bottom - paint.descent();
            canvas.drawText(w.text(), x, baseline, paint);
        }
        canvas.restore();
        paint.clearShadowLayer();
    }
}
