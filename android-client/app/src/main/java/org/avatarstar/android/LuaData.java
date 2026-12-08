package org.avatarstar.android;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;

/** Reads the server's Lua table literals as data. RPC replies cannot run Lua code. */
final class LuaData {
    private final String text;
    private int offset;

    private LuaData(String text) { this.text = new String(text.getBytes(StandardCharsets.UTF_8), StandardCharsets.ISO_8859_1); }

    static Map<String, Object> read(String text) throws IOException {
        LuaData reader = new LuaData(text);
        Map<String, Object> result = new LinkedHashMap<>();
        while (reader.peek() != 0) {
            String key = reader.word();
            reader.consume('=');
            result.put(key, reader.value(0));
            if (!reader.take(';')) reader.take(',');
        }
        return result;
    }

    private Object value(int depth) throws IOException {
        if (depth > 40) throw malformed();
        char first = peek();
        if (first == '{') return table(depth + 1);
        if (first == '"' || first == '\'') return string();
        if (first == '-' || first == '+' || first == '.' || Character.isDigit(first)) {
            int start = offset++;
            while (offset < text.length()) {
                char c = text.charAt(offset);
                if (!Character.isDigit(c) && c != '+' && c != '-' && c != '.' && c != 'e' && c != 'E') break;
                offset++;
            }
            String number = text.substring(start, offset);
            try {
                if (number.indexOf('.') < 0 && number.indexOf('e') < 0 && number.indexOf('E') < 0) {
                    return Long.parseLong(number);
                }
                return Double.parseDouble(number);
            } catch (NumberFormatException error) {
                throw malformed();
            }
        }
        return switch (word()) {
            case "true" -> Boolean.TRUE;
            case "false" -> Boolean.FALSE;
            case "nil" -> null;
            default -> throw malformed();
        };
    }

    private Map<Object, Object> table(int depth) throws IOException {
        consume('{');
        Map<Object, Object> fields = new LinkedHashMap<>();
        long index = 1;
        while (!take('}')) {
            Object key;
            if (take('[')) {
                key = value(depth);
                consume(']');
                consume('=');
            } else {
                int start = offset;
                if (Character.isLetter(peek()) || peek() == '_') {
                    String name = word();
                    if (take('=')) {
                        fields.put(name, value(depth));
                        if (take(',') || take(';')) continue;
                        consume('}');
                        return fields;
                    }
                }
                offset = start;
                key = index++;
            }
            fields.put(key, value(depth));
            if (take(',') || take(';')) continue;
            consume('}');
            return fields;
        }
        return fields;
    }

    private String string() throws IOException {
        char quote = text.charAt(offset++);
        StringBuilder result = new StringBuilder();
        while (offset < text.length()) {
            char c = text.charAt(offset++);
            if (c == quote) return new String(result.toString().getBytes(StandardCharsets.ISO_8859_1), StandardCharsets.UTF_8);
            if (c == '\\' && offset < text.length()) {
                c = text.charAt(offset++);
                if (c >= '0' && c <= '9') {
                    int number = c - '0';
                    for (int i = 0; i < 2 && offset < text.length(); i++) {
                        char digit = text.charAt(offset);
                        if (digit < '0' || digit > '9') break;
                        number = number * 10 + digit - '0';
                        offset++;
                    }
                    if (number > 255) throw malformed();
                    c = (char) number;
                } else {
                    c = switch (c) {
                        case 'n' -> '\n';
                        case 'r' -> '\r';
                        case 't' -> '\t';
                        case 'a' -> '\u0007';
                        case 'b' -> '\b';
                        case 'f' -> '\f';
                        case 'v' -> '\u000b';
                        default -> c;
                    };
                }
            }
            result.append(c);
        }
        throw malformed();
    }

    private String word() throws IOException {
        char c = peek();
        if (c != '_' && !(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z')) throw malformed();
        int start = offset++;
        while (offset < text.length() && (Character.isLetterOrDigit(text.charAt(offset)) || text.charAt(offset) == '_')) offset++;
        return text.substring(start, offset);
    }

    private char peek() {
        while (offset < text.length()) {
            char current = text.charAt(offset);
            if (Character.isWhitespace(current)) {
                offset++;
            } else if (text.startsWith("--", offset)) {
                // The server's starter-avatar data includes Lua line comments between fields.
                offset += 2;
                while (offset < text.length() && text.charAt(offset) != '\n' && text.charAt(offset) != '\r') {
                    offset++;
                }
            } else {
                return current;
            }
        }
        return 0;
    }

    private boolean take(char expected) {
        if (peek() != expected) return false;
        offset++;
        return true;
    }

    private void consume(char expected) throws IOException {
        if (!take(expected)) throw malformed();
    }

    // Only serialize values accepted by the data parser. Never execute a server-provided chunk.
    static String literal(Object value) {
        if (value == null) return "nil";
        if (value instanceof String text) {
            StringBuilder result = new StringBuilder("\"");
            for (int i = 0; i < text.length(); i++) {
                char c = text.charAt(i);
                if (c == '"' || c == '\\') result.append('\\').append(c);
                else if (c < 32 || c == 127) result.append('\\').append(Integer.toString(1000 + c), 1, 4);
                else result.append(c);
            }
            return result.append('"').toString();
        }
        if (value instanceof Number number) {
            return Double.isFinite(number.doubleValue()) ? number.toString() : "nil";
        }
        if (value instanceof Boolean flag) return flag.toString();
        if (value instanceof Map<?, ?> fields) {
            StringBuilder result = new StringBuilder("{");
            for (var entry : fields.entrySet()) {
                Object key = entry.getKey();
                if (key == null || entry.getValue() == null) continue;
                result.append('[').append(literal(key)).append("]=").append(literal(entry.getValue())).append(',');
            }
            return result.append('}').toString();
        }
        throw new IllegalArgumentException("Invalid Lua data type");
    }

    private static IOException malformed() { return new IOException("游戏服 RPC 数据格式无效"); }
}
