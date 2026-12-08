package org.avatarstar.android;

import java.util.Locale;
import java.util.regex.Pattern;

/** The original equipment resource names the mesh and then its animation and skeleton set. */
record BackDevice(String model, String animation) {
    private static final Pattern RESOURCE = Pattern.compile("(?<![a-z0-9_-])wing[0-9]+[a-z0-9_-]*(?![a-z0-9_-])", Pattern.CASE_INSENSITIVE);

    BattleMotion.FlightProfile fallbackFlight() {
        if (!model.equals("wing23_indie")) return null;
        // wing23 uses the device profile from the game's wing_flight_profiles.json.
        return new BattleMotion.FlightProfile(
                new BattleMotion.FlightPhase(1, 3.3f, 0, 1, 0, 2, 1.2f),
                new BattleMotion.FlightPhase(8, 0, 0, 0, 2.4f, 0, 8), 0, false);
    }

    static BackDevice parse(String resource) {
        if (resource == null || resource.length() > 255) return null;
        var tokens = RESOURCE.matcher(resource);
        if (!tokens.find()) return null;
        String mesh = tokens.group().toLowerCase(Locale.ROOT);
        String animation = tokens.find() ? tokens.group().toLowerCase(Locale.ROOT) : mesh;
        if (!mesh.endsWith("_indie")) mesh += "_indie";
        if (animation.endsWith("_indie")) animation = animation.substring(0, animation.length() - 6);
        return new BackDevice(mesh, animation);
    }
}
