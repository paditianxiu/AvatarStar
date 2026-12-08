package org.avatarstar.android;

import android.content.Context;
import android.content.SharedPreferences;
import android.media.AudioAttributes;
import android.media.MediaPlayer;
import android.media.SoundPool;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Log;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.HashMap;
import java.util.Map;

/** Plays original game samples without unpacking assets into shared storage. */
final class PdeAudio {
    private static final Map<String, String> EVENTS = Map.ofEntries(
            Map.entry("button", "button_2"), Map.entry("menu1st", "menu1st_3"), Map.entry("menu2nd", "menu2nd_3"),
            Map.entry("pickup", "pickup_2"), Map.entry("prompt", "prompt_2"), Map.entry("room_enter", "roomenter"),
            Map.entry("mouse_click0", "button_2"), Map.entry("mouse_click_down", "button_2"),
            Map.entry("luckydraw_expand_sq1", "ui-pr_luckydraw-expand_sq1"),
            Map.entry("luckydraw_expand_sq2", "ui-pr_luckydraw-expand_sq2"),
            Map.entry("luckydraw_expand_sq3_lp", "ui-pr_luckydraw-expand_sq3-lp"),
            Map.entry("luckydraw_expand_sq4_lp", "ui-pr_luckydraw-expand_sq4-lp"),
            Map.entry("luckydraw_case", "ui-pr_luckydraw-case"), Map.entry("luckydraw_drop", "ui-pr_luckydraw-drop"),
            Map.entry("luckydraw_up_mp", "ui-pr_luckydraw-up_mp"), Map.entry("luckydraw_up_sg", "ui-pr_luckydraw-up_sg"),
            Map.entry("rank_down", "ui-po_rank-dw"), Map.entry("rank_up", "ui-po_rank-up"),
            Map.entry("quickmatch", "ui-pr_quickmatch"));
    private static final AudioAttributes ATTRIBUTES = new AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_GAME).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build();
    private final File basePde, cache;
    private final SharedPreferences settings;
    private final HandlerThread thread = new HandlerThread("AvatarStar audio");
    private final Handler queue;
    private final Map<String, Effect> effects = new HashMap<>();
    private final Map<Integer, String> loading = new HashMap<>();
    private final java.util.Set<String> pendingPlayback = new java.util.HashSet<>();
    private final Map<String, Integer> activeStreams = new HashMap<>();
    private SoundPool pool;
    private FsbAudio musicBank, uiBank, weaponBank;
    private MediaPlayer music;
    private String track, lastMusicRequest;
    private boolean prepared, foreground, closed;
    private record Effect(int sample, boolean ready) {}

    PdeAudio(Context context, File directory) {
        basePde = new File(directory, "AvatarStar.pde");
        cache = context.getCacheDir();
        settings = context.getSharedPreferences("audio", Context.MODE_PRIVATE);
        thread.start();
        queue = new Handler(thread.getLooper());
    }

    void foreground(boolean active) {
        queue.post(() -> {
            foreground = active;
            updateMusic();
            if (!active && pool != null) {
                pool.release();
                pool = null;
                effects.clear();
                loading.clear();
                pendingPlayback.clear();
                activeStreams.clear();
            }
        });
    }

    void music(String name) {
        queue.post(() -> {
            if (name.equals(lastMusicRequest)) return;
            lastMusicRequest = name;
            releaseMusic();
            if (name.isEmpty()) return;
            try {
                if (musicBank == null) musicBank = bank("music");
                try (FileInputStream input = sample(musicBank, name)) {
                    if (input == null) {
                        Log.w(ScriptUi.TAG, "Missing PDE music " + name);
                        lastMusicRequest = null;
                        return;
                    }
                    music = new MediaPlayer();
                    music.setAudioAttributes(ATTRIBUTES);
                    music.setDataSource(input.getFD());
                    music.setLooping(true);
                    setTrackListeners(name);
                    music.prepareAsync();
                }
            } catch (IOException | RuntimeException error) {
                Log.w(ScriptUi.TAG, "Cannot play PDE music " + name, error);
                releaseMusic();
                lastMusicRequest = null;
            }
        });
    }

    private void setTrackListeners(String name) {
        music.setOnPreparedListener(player -> {
            if (music != player) return;
            prepared = true;
            track = name;
            updateMusic();
        });
        music.setOnErrorListener((player, what, extra) -> {
            if (music == player) {
                Log.w(ScriptUi.TAG, "PDE music decoder error " + name + ": " + what + ", " + extra);
                releaseMusic();
                lastMusicRequest = null;
            }
            return true;
        });
    }

    private void updateMusic() {
        if (!prepared || music == null) return;
        float volume = gain("music");
        music.setVolume(volume, volume);
        boolean playing = foreground && volume > 0;
        if (playing && !music.isPlaying()) {
            music.start();
            Log.i(ScriptUi.TAG, "Playing PDE music " + track);
        } else if (!playing && music.isPlaying()) {
            music.pause();
            Log.d(ScriptUi.TAG, "Paused PDE music " + track);
        }
    }

    void effect(String event) {
        loadEffect(EVENTS.getOrDefault(event, event), false, true);
    }

    void weapon(String sample, boolean play) {
        loadEffect("weapon/" + sample, true, play);
    }

    private void loadEffect(String name, boolean weapon, boolean play) {
        queue.post(() -> {
            if (!foreground || gain("sound effect") == 0) return;
            Effect existing = effects.get(name);
            if (existing != null) {
                if (play && existing.ready) playEffect(name, existing.sample);
                else if (play && existing.sample != 0) pendingPlayback.add(name);
                return;
            }
            try {
                FsbAudio bank;
                String sampleName;
                if (weapon) {
                    if (weaponBank == null) weaponBank = bank("weapon");
                    bank = weaponBank;
                    sampleName = name.substring("weapon/".length());
                } else {
                    if (uiBank == null) uiBank = bank("ui");
                    bank = uiBank;
                    sampleName = name;
                }
                try (FileInputStream input = sample(bank, sampleName)) {
                    if (input == null) {
                        effects.put(name, new Effect(0, false));
                        return;
                    }
                    if (pool == null) createPool();
                    int id = pool.load(input.getFD(), 0, input.getChannel().size(), 1);
                    if (id != 0) {
                        loading.put(id, name);
                        effects.put(name, new Effect(id, false));
                        if (play) pendingPlayback.add(name);
                    }
                }
            } catch (IOException | RuntimeException error) {
                Log.w(ScriptUi.TAG, "Cannot play PDE audio event " + name, error);
            }
        });
    }

    private void createPool() {
        pool = new SoundPool.Builder().setMaxStreams(6).setAudioAttributes(ATTRIBUTES).build();
        pool.setOnLoadCompleteListener((source, id, status) -> {
            if (pool != source) return;
            String name = loading.remove(id);
            if (name == null) return;
            boolean play = pendingPlayback.remove(name);
            if (status == 0) {
                effects.put(name, new Effect(id, true));
                if (play) playEffect(name, id);
            } else {
                effects.remove(name);
                pool.unload(id);
                Log.w(ScriptUi.TAG, "PDE sound decoder error " + name + ": " + status);
            }
        });
    }

    void stopEffect(String event) {
        String name = EVENTS.getOrDefault(event, event);
        queue.post(() -> {
            if (pool == null) return;
            Integer stream = activeStreams.remove(name);
            if (stream != null) pool.stop(stream);
            Effect sample = effects.get(name);
            if (sample != null && !sample.ready && sample.sample != 0) {
                loading.remove(sample.sample);
                pendingPlayback.remove(name);
                effects.remove(name);
                pool.unload(sample.sample);
            }
        });
    }

    private void playEffect(String name, int sample) {
        float volume = gain("sound effect");
        if (!foreground || volume <= 0) return;
        Integer previous = activeStreams.remove(name);
        if (previous != null) pool.stop(previous);
        int repeat = name.endsWith("-lp") ? -1 : 0;
        int stream = pool.play(sample, volume, volume, 1, repeat, 1);
        if (stream != 0) {
            activeStreams.put(name, stream);
            Log.d(ScriptUi.TAG, "Playing PDE sound " + name);
        }
    }

    int volume(String category) { return settings.getInt(category + ".volume", 30); }
    boolean muted(String category) { return settings.getBoolean(category + ".mute", false); }
    void volume(String category, int volume) {
        settings.edit().putInt(category + ".volume", Math.max(0, Math.min(100, volume))).apply();
        queue.post(() -> updateGain(category));
    }
    void muted(String category, boolean muted) {
        settings.edit().putBoolean(category + ".mute", muted).apply();
        queue.post(() -> updateGain(category));
    }
    private void updateGain(String category) {
        if (category.equals("music")) updateMusic();
        else if (category.equals("sound effect") && pool != null) {
            float volume = gain(category);
            for (int stream : activeStreams.values()) pool.setVolume(stream, volume, volume);
        }
    }

    private float gain(String category) { return muted(category) ? 0f : volume(category) / 100f; }

    private FsbAudio bank(String name) throws IOException {
        try (var input = new FileInputStream(basePde);
             var archive = new PdeArchive(input.getChannel())) {
            return new FsbAudio(archive.read("audio/" + name + ".fsb"));
        }
    }

    private FileInputStream sample(FsbAudio bank, String name) throws IOException {
        File file = File.createTempFile("pde-audio-", ".mp3", cache);
        try {
            try (FileOutputStream output = new FileOutputStream(file)) {
                if (!bank.write(name, output)) return null;
            }
            return new FileInputStream(file);
        } finally {
            if (!file.delete()) Log.w(ScriptUi.TAG, "Cannot unlink cached PDE audio");
        }
    }

    private void releaseMusic() {
        if (music != null) music.release();
        music = null;
        prepared = false;
        track = null;
    }

    void close() {
        queue.post(() -> {
            if (closed) return;
            closed = true;
            releaseMusic();
            if (pool != null) pool.release();
            pool = null;
            musicBank = uiBank = weaponBank = null;
            thread.quitSafely();
        });
    }
}
