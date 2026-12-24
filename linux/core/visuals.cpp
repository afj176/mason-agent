#include "visuals.hpp"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <map>
#include <set>

#include "live.hpp"
#include "numbers.hpp"
#include "rx.hpp"

namespace mason::visuals {

namespace {

constexpr double kPi = 3.14159265358979323846;

std::string clip(const std::string& text, size_t limit) { return utf8_length(text) > limit ? utf8_prefix(text, limit - 1) + "…" : text; }

/// A chart draws numbers up to this, above and below zero, and nothing that isn't finite (docs/design/review-fixes.md §10).
constexpr double kLargestNumber = 1e15;
/// The most points in a line or bars in a row.
constexpr size_t kMostPoints = 400;
/// The largest drawing. In a reply it is painted in one piece, on a sharp screen at twice its size, and graphics cards take
/// about 16,000 pixels each way. A wide one is scaled down there, so its width counts only in a copied picture.
constexpr double kTallest = 8000, kWidest = 16000;
/// The most boxes and arrows one diagram is laid out with ("A & B --> C & D" makes four arrows of one short line), and the
/// longest source that is read for it.
constexpr size_t kMostBoxes = 1000, kMostArrows = 4000, kLongestDiagram = 200'000;
/// A word in a drawing (a label, a title, a message) is cut here; most places cut it shorter.
constexpr size_t kLongestWords = 200;
/// A stretch without a space up to this long wraps at words: an address, a path or a key.
constexpr size_t kLongestStretch = 1000;

bool can_draw(double value) { return std::isfinite(value) && std::fabs(value) <= kLargestNumber; }

std::string number_text(double value, int decimals) { return decimal_text(value, decimals); }

/// Thousands separators for a whole number: 19836 → "19,836".
std::string grouped(double value) {
    const bool negative = value < 0;
    std::string digits = number_text(std::fabs(std::round(value)), 0);
    for (int at = static_cast<int>(digits.size()) - 3; at > 0; at -= 3) digits.insert(static_cast<size_t>(at), ",");
    return (negative ? "-" : "") + digits;
}

bool prefix_unit(const std::string& unit) { return unit == "$" || unit == "€" || unit == "£" || unit == "¥" || unit == "₹"; }

std::string xml(const std::string& text) {
    std::string out;
    for (char c : text) {
        if (c == '&') out += "&amp;";
        else if (c == '<') out += "&lt;";
        else if (c == '>') out += "&gt;";
        else if (c == '"') out += "&quot;";
        else out += c;
    }
    return out;
}

std::string hex(uint32_t rgb) {
    char buffer[8];
    std::snprintf(buffer, sizeof buffer, "#%06X", rgb & 0xFFFFFF);
    return buffer;
}

std::string num(double value) { return number_text(value, 2); }

Shape text_shape(const std::string& text, double x, double y, double size, Ink ink, int anchor = 0, bool mono = false) {
    Shape shape;
    shape.type = Shape::Type::Text;
    shape.text = text;
    shape.x = x;
    shape.y = y;
    shape.size = size;
    shape.ink = ink;
    shape.anchor = anchor;
    shape.mono = mono;
    return shape;
}

Shape line_shape(std::vector<std::pair<double, double>> points, Ink ink, double width = 1, bool arrow = false, bool dashed = false) {
    Shape shape;
    shape.type = Shape::Type::Line;
    shape.points = std::move(points);
    shape.ink = ink;
    shape.width = width;
    shape.arrow = arrow;
    shape.dashed = dashed;
    return shape;
}

Shape rect_shape(double x, double y, double w, double h, double radius, Ink ink, int series = 0) {
    Shape shape;
    shape.type = Shape::Type::Rect;
    shape.x = x;
    shape.y = y;
    shape.w = w;
    shape.h = h;
    shape.radius = radius;
    shape.ink = ink;
    shape.series = series;
    return shape;
}

}  // namespace

double text_width(const std::string& text, double size, bool mono) { return static_cast<double>(utf8_length(text)) * size * (mono ? 0.6 : 0.55); }

std::string svg(const Drawing& drawing, const Palette& palette) {
    const auto ink = [&](Ink which, int series) -> uint32_t {
        switch (which) {
            case Ink::Text: return palette.text;
            case Ink::Muted: return palette.muted;
            case Ink::Grid: return palette.grid;
            case Ink::Series: return palette.series.empty() ? palette.text : palette.series[static_cast<size_t>(series) % palette.series.size()];
            case Ink::Node: return palette.node;
            case Ink::NodeLine: return palette.node_line;
            case Ink::Edge: return palette.edge;
            case Ink::Card: return palette.card;
        }
        return palette.text;
    };
    std::string out = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"" + num(drawing.width) + "\" height=\"" + num(drawing.height) + "\" viewBox=\"0 0 " + num(drawing.width) + " " +
                      num(drawing.height) + "\" role=\"img\" aria-label=\"" + xml(drawing.description) + "\">\n";
    out += "<defs><marker id=\"arrow\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"7\" markerHeight=\"7\" orient=\"auto\"><path d=\"M0 0 10 5 0 10z\" fill=\"" + hex(palette.edge) +
           "\"/></marker></defs>\n";
    out += "<rect width=\"100%\" height=\"100%\" fill=\"" + hex(palette.card) + "\"/>\n";
    for (const Shape& shape : drawing.shapes) {
        const std::string colour = hex(ink(shape.ink, shape.series));
        const std::string opacity = shape.alpha < 1 ? " opacity=\"" + num(shape.alpha) + "\"" : "";
        switch (shape.type) {
            case Shape::Type::Rect:
                if (shape.ink == Ink::Node) {
                    out += "<rect x=\"" + num(shape.x) + "\" y=\"" + num(shape.y) + "\" width=\"" + num(shape.w) + "\" height=\"" + num(shape.h) + "\" rx=\"" + num(shape.radius) + "\" fill=\"" + colour +
                           "\" stroke=\"" + hex(palette.node_line) + "\"/>\n";
                } else {
                    out += "<rect x=\"" + num(shape.x) + "\" y=\"" + num(shape.y) + "\" width=\"" + num(shape.w) + "\" height=\"" + num(shape.h) + "\" rx=\"" + num(shape.radius) + "\" fill=\"" + colour + "\"" +
                           opacity + "/>\n";
                }
                break;
            case Shape::Type::Line: {
                std::string points;
                for (const auto& [x, y] : shape.points) points += (points.empty() ? "" : " ") + num(x) + "," + num(y);
                out += "<polyline points=\"" + points + "\" fill=\"none\" stroke=\"" + colour + "\" stroke-width=\"" + num(shape.width) + "\"" + (shape.dashed ? " stroke-dasharray=\"4 3\"" : "") +
                       (shape.arrow ? " marker-end=\"url(#arrow)\"" : "") + opacity + "/>\n";
                break;
            }
            case Shape::Type::Polygon: {
                std::string points;
                for (const auto& [x, y] : shape.points) points += (points.empty() ? "" : " ") + num(x) + "," + num(y);
                out += "<polygon points=\"" + points + "\" fill=\"" + colour + "\"" + opacity + "/>\n";
                break;
            }
            case Shape::Type::Text: {
                const char* anchor = shape.anchor == 1 ? "middle" : shape.anchor == 2 ? "end" : "start";
                out += "<text x=\"" + num(shape.x) + "\" y=\"" + num(shape.y) + "\" font-family=\"" + (shape.mono ? "JetBrains Mono,monospace" : "Inter,sans-serif") + "\" font-size=\"" + num(shape.size) +
                       "\" text-anchor=\"" + anchor + "\" fill=\"" + colour + "\"" + (shape.bold ? " font-weight=\"600\"" : "") + ">" + xml(shape.text) + "</text>\n";
                break;
            }
            case Shape::Type::Arc: {
                const double outer = shape.radius, inner = shape.inner;
                const double sweep = shape.end - shape.start;
                const int large = sweep > kPi ? 1 : 0;
                const auto at = [&](double r, double angle) { return num(shape.x + r * std::cos(angle)) + " " + num(shape.y + r * std::sin(angle)); };
                if (sweep >= 2 * kPi - 1e-6) {
                    // A whole ring: two halves.
                    out += "<circle cx=\"" + num(shape.x) + "\" cy=\"" + num(shape.y) + "\" r=\"" + num((outer + inner) / 2) + "\" fill=\"none\" stroke=\"" + colour + "\" stroke-width=\"" +
                           num(std::max(1.0, outer - inner)) + "\"/>\n";
                    if (inner == 0) out += "<circle cx=\"" + num(shape.x) + "\" cy=\"" + num(shape.y) + "\" r=\"" + num(outer) + "\" fill=\"" + colour + "\"/>\n";
                    break;
                }
                std::string path = "M" + at(outer, shape.start) + " A" + num(outer) + " " + num(outer) + " 0 " + std::to_string(large) + " 1 " + at(outer, shape.end);
                if (inner > 0) path += " L" + at(inner, shape.end) + " A" + num(inner) + " " + num(inner) + " 0 " + std::to_string(large) + " 0 " + at(inner, shape.start) + " Z";
                else path += " L" + num(shape.x) + " " + num(shape.y) + " Z";
                out += "<path d=\"" + path + "\" fill=\"" + colour + "\"/>\n";
                break;
            }
        }
    }
    return out + "</svg>\n";
}

// ---- charts ----

std::optional<Chart> parse_chart(const std::string& source, std::string& problem) {
    problem.clear();
    const json value = json::parse(source, nullptr, false);
    if (value.is_discarded()) { problem = "it isn't valid JSON"; return std::nullopt; }
    if (!value.is_object()) { problem = "it should be one JSON object"; return std::nullopt; }
    Chart chart;
    const auto word = [&](const char* key) { return value.contains(key) && value[key].is_string() ? to_lower(trim(value[key].get<std::string>())) : std::string(); };
    chart.kind = word("kind");
    if (chart.kind.empty()) chart.kind = word("type");
    if (chart.kind.empty() || chart.kind == "bars") chart.kind = "bar";
    if (chart.kind == "pie") chart.kind = "donut";
    static const std::set<std::string> kinds = {"bar", "line", "area", "donut", "number"};
    if (!kinds.count(chart.kind)) { problem = "“" + chart.kind + "” isn't a kind Mason draws (bar, line, area, donut or number)"; return std::nullopt; }
    const auto text_of = [](const json& item) -> std::string {
        if (item.is_string()) return clip(item.get<std::string>(), kLongestWords);
        if (item.is_number()) return number_text(item.get<double>(), 6);
        return "";
    };
    if (value.contains("title")) chart.title = text_of(value["title"]);
    if (value.contains("unit")) chart.unit = text_of(value["unit"]);
    if (value.contains("note")) chart.note = text_of(value["note"]);
    if (value.contains("x")) {
        if (!value["x"].is_array()) { problem = "“x” should be a list of labels"; return std::nullopt; }
        for (const json& item : value["x"]) chart.x.push_back(text_of(item));
    }
    const auto read_value = [&](const json& item, Series& series) {
        std::optional<double> number;
        if (item.is_number()) number = item.get<double>();
        else if (item.is_string()) number = tables::number(item.get<std::string>());
        if (number && can_draw(*number)) { series.values.push_back(*number); return true; }
        problem = "a value in “" + (series.name.empty() ? std::string("the series") : series.name) + (number ? "” is too large to draw" : "” isn't a number");
        return false;
    };
    const auto read_values = [&](const json& list, Series& series) {
        if (!list.is_array()) { problem = "the values of “" + (series.name.empty() ? std::string("the series") : series.name) + "” should be a list of numbers"; return false; }
        return std::all_of(list.begin(), list.end(), [&](const json& item) { return read_value(item, series); });
    };
    if (value.contains("series")) {
        if (!value["series"].is_array()) { problem = "“series” should be a list"; return std::nullopt; }
        for (const json& item : value["series"]) {
            Series series;
            if (item.is_object()) {
                if (item.contains("name")) series.name = text_of(item["name"]);
                if (!item.contains("values")) { problem = "a series has no values"; return std::nullopt; }
                if (!read_values(item["values"], series)) return std::nullopt;
            } else if (!read_values(item, series)) {
                return std::nullopt;
            }
            chart.series.push_back(std::move(series));
        }
    } else if (value.contains("values")) {
        Series series;
        series.name = chart.title;
        if (!read_values(value["values"], series)) return std::nullopt;
        chart.series.push_back(std::move(series));
    } else if (value.contains("value")) {
        Series series;
        if (!read_value(value["value"], series)) return std::nullopt;
        chart.series.push_back(std::move(series));
    }
    if (chart.series.empty() || (chart.kind == "number" && chart.series[0].values.empty()) || std::all_of(chart.series.begin(), chart.series.end(), [](const Series& series) { return series.values.empty(); })) {
        problem = "it has no numbers to draw";
        return std::nullopt;
    }
    size_t longest = 0;
    for (const Series& series : chart.series) longest = std::max(longest, series.values.size());
    if (chart.kind != "number") {
        if (chart.x.empty()) {
            for (size_t i = 0; i < longest; i++) chart.x.push_back(std::to_string(i + 1));
        }
        for (const Series& series : chart.series) {
            if (series.values.size() != chart.x.size()) {
                problem = "“" + (series.name.empty() ? std::string("a series") : series.name) + "” has " + std::to_string(series.values.size()) + " values for " + std::to_string(chart.x.size()) + " labels";
                return std::nullopt;
            }
        }
        if (chart.x.size() > kMostPoints) { problem = "it has more than " + std::to_string(kMostPoints) + " points"; return std::nullopt; }
    }
    if (chart.kind == "donut" && std::any_of(chart.series[0].values.begin(), chart.series[0].values.end(), [](double v) { return v < 0; })) {
        problem = "a donut can't show negative values";
        return std::nullopt;
    }
    if (chart.kind == "donut" && std::none_of(chart.series[0].values.begin(), chart.series[0].values.end(), [](double v) { return v > 0; })) {
        problem = "a donut needs a value above zero";
        return std::nullopt;
    }
    return chart;
}

std::string chart_json(const Chart& chart) {
    json value = {{"kind", chart.kind}};
    if (!chart.title.empty()) value["title"] = chart.title;
    if (!chart.x.empty()) value["x"] = chart.x;
    json series = json::array();
    for (const Series& item : chart.series) series.push_back({{"name", item.name}, {"values", item.values}});
    value["series"] = series;
    if (!chart.unit.empty()) value["unit"] = chart.unit;
    return value.dump();
}

std::string format_value(double value, const std::string& unit, bool compact) {
    const double size = std::fabs(value);
    std::string body;
    if (compact && size >= 1e9) body = number_text(size / 1e9, 1) + "B";
    else if (compact && size >= 1e6) body = number_text(size / 1e6, 1) + "M";
    else if (compact && size >= 1e3) body = number_text(size / 1e3, 1) + "k";
    else if (!compact && size >= 1000 && std::floor(size) == size) body = grouped(size);
    else body = number_text(size, size >= 100 ? 0 : size >= 10 ? 1 : 2);
    const std::string sign = value < 0 ? "-" : "";
    if (unit.empty()) return sign + body;
    if (prefix_unit(unit)) return sign + unit + body;
    if (unit == "%") return sign + body + "%";
    return sign + body + " " + unit;
}

std::vector<double> ticks(double low, double high, int wanted) {
    if (!(high > low)) high = low + 1;
    const double raw = (high - low) / std::max(1, wanted);
    const double magnitude = std::pow(10.0, std::floor(std::log10(raw)));
    const double norm = raw / magnitude;
    const double step = (norm < 1.5 ? 1 : norm < 3 ? 2 : norm < 7 ? 5 : 10) * magnitude;
    // Numbers this close to zero have no steps between them.
    if (!(step > 0) || !std::isfinite(step)) return {low, high};
    std::vector<double> found;
    const double first = std::floor(low / step + 1e-9) * step;
    for (double value = first; value <= high + step * 0.999 && found.size() < 20; value += step) {
        found.push_back(std::fabs(value) < step * 1e-9 ? 0 : value);
        if (value >= high - 1e-9) break;
    }
    return found;
}

Drawing draw_chart(const Chart& chart, double width, double height) {
    Drawing drawing;
    drawing.width = width;
    drawing.height = height;
    const std::string title = chart.title.empty() ? (chart.series.empty() ? "chart" : chart.series[0].name) : chart.title;
    if (chart.series.empty()) return drawing;
    if (chart.kind == "number") {
        const Series& series = chart.series[0];
        const double value = series.values.empty() ? 0 : series.values.back();
        Shape big = text_shape(format_value(value, chart.unit, false), width / 2, height / 2 + 6, 40, Ink::Text, 1);
        big.bold = true;
        drawing.shapes.push_back(big);
        std::string caption = !chart.x.empty() ? chart.x.back() : series.name;
        const double before = series.values.size() >= 2 ? series.values[series.values.size() - 2] : 0;
        if (const double change = (value - before) / std::fabs(before) * 100; before != 0 && can_draw(change)) {
            caption += (caption.empty() ? "" : " · ") + std::string(change >= 0 ? "+" : "") + number_text(change, 1) + "% from " +
                       (chart.x.size() >= 2 ? chart.x[chart.x.size() - 2] : std::string("before"));
        }
        if (!caption.empty()) drawing.shapes.push_back(text_shape(caption, width / 2, height / 2 + 34, 12, Ink::Muted, 1));
        drawing.description = title + ": " + format_value(value, chart.unit, false);
        return drawing;
    }
    if (chart.kind == "donut") {
        const Series& series = chart.series[0];
        double total = 0;
        for (double value : series.values) total += value;
        const double radius = std::max(20.0, height / 2 - 12), cx = 20 + radius, cy = height / 2;
        double angle = -kPi / 2;
        for (size_t i = 0; i < series.values.size(); i++) {
            const double sweep = total > 0 ? series.values[i] / total * 2 * kPi : 0;
            Shape slice;
            slice.type = Shape::Type::Arc;
            slice.ink = Ink::Series;
            slice.series = static_cast<int>(i);
            slice.x = cx;
            slice.y = cy;
            slice.radius = radius;
            slice.inner = radius * 0.6;
            slice.start = angle;
            slice.end = angle + sweep;
            angle += sweep;
            if (sweep > 0) drawing.shapes.push_back(slice);
        }
        // The legend: a square, the label and its share.
        const double left = cx + radius + 28;
        const double row = std::min(22.0, (height - 16) / std::max<size_t>(1, series.values.size()));
        double y = cy - row * static_cast<double>(series.values.size()) / 2 + row / 2;
        for (size_t i = 0; i < series.values.size(); i++) {
            drawing.shapes.push_back(rect_shape(left, y - 5, 10, 10, 2, Ink::Series, static_cast<int>(i)));
            const std::string label = i < chart.x.size() ? chart.x[i] : series.name;
            drawing.shapes.push_back(text_shape(clip(label, 28), left + 16, y + 4, 11, Ink::Text));
            const std::string share = total > 0 ? number_text(series.values[i] / total * 100, 0) + "%" : "";
            drawing.shapes.push_back(text_shape(format_value(series.values[i], chart.unit) + (share.empty() ? "" : " · " + share), left + 16 + text_width(clip(label, 28), 11, false) + 10, y + 4, 11,
                                                Ink::Muted));
            y += row;
        }
        drawing.description = "Donut chart of " + title;
        return drawing;
    }
    // Bars, a line or an area against an axis.
    double low = 0, high = 0;
    bool first = true;
    for (const Series& series : chart.series) {
        for (double value : series.values) {
            if (first) { low = std::min(0.0, value); high = std::max(0.0, value); first = false; }
            low = std::min(low, value);
            high = std::max(high, value);
        }
    }
    if (chart.kind != "bar" && low > 0) low = 0;
    const std::vector<double> marks = ticks(low, high, 3);
    const double axis_low = marks.front(), axis_high = marks.back() > axis_low ? marks.back() : axis_low + 1;
    double label_width = 0;
    for (double mark : marks) label_width = std::max(label_width, text_width(format_value(mark, chart.unit), 10, false));
    const bool legend = chart.series.size() > 1;
    const double left = 14 + label_width + 12, right = width - 14, top = legend ? 30 : 20, bottom = height - 25;
    const auto y_of = [&](double value) { return bottom - (value - axis_low) / (axis_high - axis_low) * (bottom - top); };
    for (double mark : marks) {
        const double y = y_of(mark);
        drawing.shapes.push_back(line_shape({{left, y}, {right, y}}, Ink::Grid));
        drawing.shapes.push_back(text_shape(format_value(mark, chart.unit), 14, y + 4, 10, Ink::Muted));
    }
    if (legend) {
        double x = right;
        for (size_t s = chart.series.size(); s-- > 0;) {
            const std::string name = clip(chart.series[s].name.empty() ? "Series " + std::to_string(s + 1) : chart.series[s].name, 24);
            x -= text_width(name, 11, false);
            drawing.shapes.push_back(text_shape(name, x, 14, 11, Ink::Muted));
            x -= 14;
            drawing.shapes.push_back(rect_shape(x, 6, 9, 9, 2, Ink::Series, static_cast<int>(s)));
            x -= 14;
        }
    }
    const size_t groups = chart.x.size();
    const double group_width = (right - left) / static_cast<double>(std::max<size_t>(1, groups));
    const double zero = y_of(std::clamp(0.0, axis_low, axis_high));
    if (chart.kind == "bar") {
        const double bars = static_cast<double>(chart.series.size());
        const double bar_width = std::max(2.0, std::min(group_width * 0.67, 64.0 * bars) / bars);
        for (size_t g = 0; g < groups; g++) {
            const double middle = left + group_width * (static_cast<double>(g) + 0.5);
            for (size_t s = 0; s < chart.series.size(); s++) {
                // A number's chart drawn as bars or a line may have more labels than values.
                if (g >= chart.series[s].values.size()) continue;
                const double value = chart.series[s].values[g];
                const double x = middle - bar_width * bars / 2 + bar_width * static_cast<double>(s);
                const double y = y_of(value);
                drawing.shapes.push_back(rect_shape(x + (bars > 1 ? 1 : 0), std::min(y, zero), bar_width - (bars > 1 ? 2 : 0), std::max(1.0, std::fabs(zero - y)), 3, Ink::Series, static_cast<int>(s)));
            }
        }
    } else {
        for (size_t s = 0; s < chart.series.size(); s++) {
            std::vector<std::pair<double, double>> points;
            for (size_t g = 0; g < std::min(groups, chart.series[s].values.size()); g++) points.push_back({left + group_width * (static_cast<double>(g) + 0.5), y_of(chart.series[s].values[g])});
            if (chart.kind == "area" && !points.empty()) {
                Shape area;
                area.type = Shape::Type::Polygon;
                area.ink = Ink::Series;
                area.series = static_cast<int>(s);
                area.alpha = 0.22;
                area.points = points;
                area.points.push_back({points.back().first, zero});
                area.points.push_back({points.front().first, zero});
                drawing.shapes.push_back(area);
            }
            Shape line = line_shape(points, Ink::Series, 2);
            line.series = static_cast<int>(s);
            drawing.shapes.push_back(line);
            if (groups <= 40) {
                for (const auto& [x, y] : points) {
                    Shape dot;
                    dot.type = Shape::Type::Arc;
                    dot.ink = Ink::Series;
                    dot.series = static_cast<int>(s);
                    dot.x = x;
                    dot.y = y;
                    dot.radius = 3;
                    dot.start = 0;
                    dot.end = 2 * kPi;
                    drawing.shapes.push_back(dot);
                }
            }
        }
    }
    // The labels under the axis, thinned out when they would run into each other.
    double widest = 0;
    for (const std::string& label : chart.x) widest = std::max(widest, text_width(clip(label, 14), 10, false));
    const size_t every = std::max<size_t>(1, static_cast<size_t>(std::ceil((widest + 8) / std::max(1.0, group_width))));
    for (size_t g = 0; g < groups; g += every) {
        drawing.shapes.push_back(text_shape(clip(chart.x[g], 14), left + group_width * (static_cast<double>(g) + 0.5), height - 10, 10, Ink::Muted, 1));
    }
    const Series& main = chart.series[0];
    const std::string kind_words = chart.kind == "bar" ? "Bar chart" : chart.kind == "line" ? "Line chart" : "Area chart";
    drawing.description = kind_words + " of " + title;
    if (!main.values.empty() && !chart.x.empty()) {
        drawing.description += ", from " + format_value(main.values.front(), chart.unit, false) + " in " + chart.x.front() + " to " + format_value(main.values.back(), chart.unit, false) + " in " + chart.x.back();
    }
    return drawing;
}

bool looks_like_dates(const std::vector<std::string>& labels) {
    if (labels.size() < 2) return false;
    static const rx::regex date(
        R"(^\s*((jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?(\s+'?\d{2,4})?|(mon|tue|wed|thu|fri|sat|sun)[a-z]*|\d{4}-\d{1,2}(-\d{1,2})?|\d{1,2}/\d{1,2}(/\d{2,4})?|q[1-4]\s*('?\d{2,4})?|(19|20)\d{2}(\s*q[1-4])?|(week|wk|day|month)\s*\d+|h[12]\s*\d{0,4})\s*$)",
        rx::regex::icase);
    return std::all_of(labels.begin(), labels.end(), [](const std::string& label) { return rx::regex_match(label, date); });
}

std::optional<Chart> chart_from_table(const TableData& table) {
    std::vector<size_t> columns;
    for (size_t column = 1; column < table.headers.size(); column++) {
        if (numeric_column(table, column)) columns.push_back(column);
    }
    if (columns.empty() || table.rows.empty() || table.rows.size() > kMostPoints) return std::nullopt;
    Chart chart;
    for (const auto& row : table.rows) chart.x.push_back(row.empty() ? "" : row[0]);
    const bool dates = looks_like_dates(chart.x);
    chart.kind = dates ? "line" : "bar";
    if (!dates) columns.resize(1);
    else if (columns.size() > 3) columns.resize(3);
    std::vector<std::string> names;
    for (size_t column : columns) {
        Series series;
        series.name = table.headers[column];
        for (const auto& row : table.rows) series.values.push_back(tables::number(row[column]).value_or(0));
        if (!std::all_of(series.values.begin(), series.values.end(), can_draw)) return std::nullopt;
        names.push_back(series.name);
        chart.series.push_back(std::move(series));
    }
    // The unit the first column's cells carry.
    for (const auto& row : table.rows) {
        const std::string cell = trim(row[columns[0]]);
        if (cell.empty()) continue;
        for (const char* sign : {"$", "€", "£", "¥"}) {
            if (starts_with(cell, sign) || starts_with(cell, std::string("-") + sign)) chart.unit = sign;
        }
        if (ends_with(cell, "%")) chart.unit = "%";
        break;
    }
    chart.title = join(names, " and ") + " by " + to_lower(table.headers[0]);
    if (!chart.title.empty()) chart.title[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(chart.title[0])));
    return chart;
}

// ---- diagrams ----

const char* const kNotDrawn = "This kind of diagram isn't drawn yet";
const char* const kUndrawn = "This block could not be drawn.";

namespace {

std::string unquote(std::string text) {
    text = trim(text);
    if (text.size() >= 2 && ((text.front() == '"' && text.back() == '"') || (text.front() == '\'' && text.back() == '\''))) text = text.substr(1, text.size() - 2);
    text = replace_all(text, "<br>", " ");
    text = replace_all(text, "<br/>", " ");
    text = replace_all(text, "#quot;", "\"");
    return trim(text);
}

/// Statements of a mermaid line: split at ';' outside brackets and quotes.
std::vector<std::string> statements(const std::string& line) {
    std::vector<std::string> found;
    std::string current;
    int depth = 0;
    bool quoted = false;
    for (char c : line) {
        if (c == '"') quoted = !quoted;
        if (!quoted && (c == '[' || c == '(' || c == '{')) depth++;
        if (!quoted && (c == ']' || c == ')' || c == '}')) depth = std::max(0, depth - 1);
        if (c == ';' && depth == 0 && !quoted) {
            if (!trim(current).empty()) found.push_back(trim(current));
            current.clear();
            continue;
        }
        current += c;
    }
    if (!trim(current).empty()) found.push_back(trim(current));
    return found;
}

constexpr const char* kTooLarge = "The diagram is too large";

struct FlowParser {
    Diagram& diagram;
    std::map<std::string, size_t> index;

    void node(const std::string& id, const std::string& label, const std::string& shape) {
        auto found = index.find(id);
        if (found == index.end()) {
            if (diagram.nodes.size() == kMostBoxes) diagram.problem = kTooLarge;
            index[id] = diagram.nodes.size();
            diagram.nodes.push_back({id, clip(label.empty() ? id : label, kLongestWords), shape.empty() ? "box" : shape});
            return;
        }
        Node& existing = diagram.nodes[found->second];
        if (!label.empty()) existing.label = label;
        if (!shape.empty()) existing.shape = shape;
    }

    /// Reads one node at `at`: its id and an optional shape with a label. Returns false when there is none.
    bool read_node(const std::string& text, size_t& at, std::string& id) {
        while (at < text.size() && std::isspace(static_cast<unsigned char>(text[at]))) at++;
        const size_t start = at;
        while (at < text.size()) {
            const unsigned char c = static_cast<unsigned char>(text[at]);
            if (std::isalnum(c) || c == '_' || c >= 0x80 || (c == '.' && at + 1 < text.size() && text[at + 1] != '-' && text[at + 1] != '.') ||
                (c == '-' && at + 1 < text.size() && std::isalnum(static_cast<unsigned char>(text[at + 1])) && at > start)) {
                at++;
                continue;
            }
            break;
        }
        if (at == start) return false;
        id = text.substr(start, at - start);
        static const std::vector<std::tuple<std::string, std::string, std::string>> shapes = {
            {"(((", ")))", "circle"}, {"((", "))", "circle"}, {"([", "])", "round"}, {"[[", "]]", "box"}, {"[(", ")]", "box"}, {"[/", "/]", "box"}, {"[\\", "\\]", "box"},
            {"{{", "}}", "diamond"}, {"[", "]", "box"},   {"(", ")", "round"},    {"{", "}", "diamond"}, {">", "]", "box"}};
        std::string label, shape;
        for (const auto& [open, close, kind] : shapes) {
            if (text.compare(at, open.size(), open) != 0) continue;
            const size_t end = text.find(close, at + open.size());
            if (end == std::string::npos) continue;
            label = clip(unquote(text.substr(at + open.size(), end - at - open.size())), kLongestWords);
            shape = kind;
            at = end + close.size();
            break;
        }
        // A class given with ":::name" is styling only.
        if (text.compare(at, 3, ":::") == 0) {
            at += 3;
            while (at < text.size() && (std::isalnum(static_cast<unsigned char>(text[at])) || text[at] == '_' || text[at] == '-')) at++;
        }
        node(id, label, shape);
        return true;
    }

    bool read_group(const std::string& text, size_t& at, std::vector<std::string>& ids) {
        std::string id;
        if (!read_node(text, at, id)) return false;
        ids.push_back(id);
        while (diagram.problem.empty()) {
            size_t look = at;
            while (look < text.size() && std::isspace(static_cast<unsigned char>(text[look]))) look++;
            if (look < text.size() && text[look] == '&') {
                look++;
                if (!read_node(text, look, id)) return false;
                ids.push_back(id);
                at = look;
                continue;
            }
            return true;
        }
        return false;
    }

    bool read_link(const std::string& text, size_t& at, Edge& edge) {
        static const rx::regex worded(R"(^\s*(--|==|-\.)\s+([^>|]+?)\s+(-{2,}>|={2,}>|\.-+>|-{3,}|={3,}|\.-+))");
        static const rx::regex plain(R"(^\s*<?(-{2,}>|-{3,}|={2,}>|={3,}|-\.+->|-\.+-|--o|--x|~~~)\s*(\|([^|]*)\|)?)");
        rx::smatch match;
        const std::string rest = text.substr(at);
        if (rx::regex_search(rest, match, worded, rx::regex_constants::match_continuous)) {
            const std::string arrow = match[3].str();
            edge.label = clip(unquote(match[2].str()), kLongestWords);
            edge.arrow = arrow.back() == '>';
            edge.dashed = match[1].str() == "-." || arrow.find('.') != std::string::npos;
            edge.thick = arrow.find('=') != std::string::npos;
            at += static_cast<size_t>(match.length(0));
            return true;
        }
        if (rx::regex_search(rest, match, plain, rx::regex_constants::match_continuous)) {
            const std::string arrow = match[1].str();
            edge.label = match[3].matched ? clip(unquote(match[3].str()), kLongestWords) : "";
            edge.arrow = arrow.back() == '>';
            edge.dashed = arrow.find('.') != std::string::npos;
            edge.thick = arrow.find('=') != std::string::npos;
            at += static_cast<size_t>(match.length(0));
            return true;
        }
        return false;
    }

    void statement(const std::string& text) {
        const std::string lower = to_lower(text);
        for (const char* skip : {"classdef ", "class ", "style ", "linkstyle ", "click ", "subgraph", "direction "}) {
            if (starts_with(lower, skip)) return;
        }
        if (lower == "end") return;
        size_t at = 0;
        std::vector<std::string> from;
        if (!read_group(text, at, from)) return;
        while (true) {
            Edge link;
            if (!read_link(text, at, link)) break;
            std::vector<std::string> to;
            if (!read_group(text, at, to)) break;
            if (diagram.edges.size() + from.size() * to.size() > kMostArrows) diagram.problem = kTooLarge;
            if (!diagram.problem.empty()) return;
            for (const std::string& a : from) {
                for (const std::string& b : to) {
                    Edge edge = link;
                    edge.from = a;
                    edge.to = b;
                    diagram.edges.push_back(edge);
                }
            }
            from = to;
        }
    }
};

}  // namespace

Diagram parse_mermaid(const std::string& source) {
    Diagram diagram;
    if (source.size() > kLongestDiagram) { diagram.problem = kTooLarge; return diagram; }
    std::vector<std::string> lines;
    for (std::string line : split(replace_all(source, "\r\n", "\n"), '\n')) {
        const size_t comment = line.find("%%");
        if (comment != std::string::npos) line.erase(comment);
        if (!trim(line).empty()) lines.push_back(trim(line));
    }
    // A front-matter block (--- ... ---) is settings only.
    if (!lines.empty() && lines.front() == "---") {
        const auto close = std::find(lines.begin() + 1, lines.end(), "---");
        if (close != lines.end()) lines.erase(lines.begin(), close + 1);
    }
    if (lines.empty()) { diagram.problem = "The diagram is empty"; return diagram; }
    std::vector<std::string> first = statements(lines.front());
    const std::string header = first.empty() ? "" : first.front();
    const std::vector<std::string> words = split(header, ' ', false);
    const std::string kind = words.empty() ? "" : to_lower(words[0]);
    std::vector<std::string> body;
    for (size_t i = 1; i < first.size(); i++) body.push_back(first[i]);
    for (size_t i = 1; i < lines.size(); i++) {
        for (const std::string& part : statements(lines[i])) body.push_back(part);
    }
    if (kind == "flowchart" || kind == "graph") {
        diagram.kind = "flowchart";
        diagram.direction = "TD";
        if (words.size() > 1) {
            diagram.direction = words[1];
            for (char& c : diagram.direction) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
        }
        if (diagram.direction == "TB") diagram.direction = "TD";
        if (diagram.direction != "LR" && diagram.direction != "RL" && diagram.direction != "TD" && diagram.direction != "BT") diagram.direction = "TD";
        FlowParser parser{diagram, {}};
        for (const std::string& line : body) {
            if (diagram.problem.empty()) parser.statement(line);
        }
        if (diagram.nodes.empty()) diagram.problem = "The diagram has no boxes";
        return diagram;
    }
    if (kind == "sequencediagram") {
        diagram.kind = "sequence";
        std::map<std::string, size_t> index;
        const auto participant = [&](const std::string& id, const std::string& label) {
            const std::string key = trim(id);
            auto found = index.find(key);
            if (found == index.end()) {
                index[key] = diagram.nodes.size();
                diagram.nodes.push_back({key, label.empty() ? key : label, "box"});
            } else if (!label.empty()) {
                diagram.nodes[found->second].label = label;
            }
        };
        static const rx::regex declared(R"(^(participant|actor)\s+(.+?)(\s+as\s+(.+))?$)", rx::regex::icase);
        static const rx::regex message(R"(^([^:]+?)\s*(-{1,2}>>|-{1,2}>|-{1,2}\)|-{1,2}x)\s*[+-]?\s*([^:]+?)\s*:\s*(.*)$)");
        for (const std::string& line : body) {
            rx::smatch match;
            if (rx::regex_match(line, match, declared)) {
                participant(unquote(match[2].str()), match[4].matched ? unquote(match[4].str()) : "");
                continue;
            }
            if (rx::regex_match(line, match, message)) {
                Message item;
                item.from = trim(match[1].str());
                item.to = trim(match[3].str());
                item.text = clip(unquote(match[4].str()), kLongestWords);
                const std::string arrow = match[2].str();
                item.dashed = starts_with(arrow, "--");
                item.arrow = arrow.find('>') != std::string::npos || arrow.find(')') != std::string::npos || arrow.find('x') != std::string::npos;
                participant(item.from, "");
                participant(item.to, "");
                diagram.messages.push_back(item);
            }
        }
        if (diagram.nodes.empty()) diagram.problem = "The diagram has no participants";
        return diagram;
    }
    diagram.problem = kNotDrawn;
    return diagram;
}

Drawing draw_diagram(const Diagram& diagram) {
    Drawing drawing;
    if (diagram.kind == "sequence") {
        double box = 96;
        for (const Node& node : diagram.nodes) box = std::max(box, text_width(clip(node.label, 36), 12, true) + 28);
        double spacing = box + 40;
        for (const Message& message : diagram.messages) spacing = std::max(spacing, text_width(message.text, 11, false) + 40);
        spacing = std::min(spacing, 320.0);
        std::map<std::string, double> centre;
        const double top = 12, head = 34;
        for (size_t i = 0; i < diagram.nodes.size(); i++) centre[diagram.nodes[i].id] = 20 + box / 2 + spacing * static_cast<double>(i);
        const double bottom = top + head + 24 + 36.0 * static_cast<double>(diagram.messages.size()) + 8;
        for (const Node& node : diagram.nodes) {
            const double x = centre[node.id];
            drawing.shapes.push_back(line_shape({{x, top + head}, {x, bottom}}, Ink::NodeLine, 1, false, true));
            drawing.shapes.push_back(rect_shape(x - box / 2, top, box, head, 8, Ink::Node));
            drawing.shapes.push_back(text_shape(clip(node.label, 36), x, top + head / 2 + 4, 12, Ink::Text, 1, true));
        }
        double y = top + head + 30;
        double right = 20 + box + spacing * static_cast<double>(std::max<size_t>(1, diagram.nodes.size()) - 1) + 20;
        std::vector<std::string> said;
        for (const Message& message : diagram.messages) {
            const double a = centre[message.from], b = centre[message.to];
            if (message.from == message.to) {
                drawing.shapes.push_back(line_shape({{a, y - 8}, {a + 40, y - 8}, {a + 40, y + 8}, {a + 4, y + 8}}, Ink::Edge, 1.4, message.arrow, message.dashed));
                drawing.shapes.push_back(text_shape(message.text, a + 46, y + 4, 11, Ink::Muted));
                right = std::max(right, a + 46 + text_width(message.text, 11, false) + 10);
            } else {
                drawing.shapes.push_back(line_shape({{a, y}, {b + (b > a ? -3 : 3), y}}, Ink::Edge, 1.4, message.arrow, message.dashed));
                drawing.shapes.push_back(text_shape(message.text, (a + b) / 2, y - 6, 11, Ink::Muted, 1));
            }
            said.push_back(message.from + " to " + message.to + (message.text.empty() ? "" : ": " + message.text));
            y += 36;
        }
        drawing.width = right;
        drawing.height = bottom + 8;
        drawing.description = "Sequence diagram: " + join(said, "; ");
        return drawing;
    }
    if (diagram.kind != "flowchart" || diagram.nodes.empty()) return drawing;
    const size_t count = diagram.nodes.size();
    std::map<std::string, size_t> index;
    for (size_t i = 0; i < count; i++) index[diagram.nodes[i].id] = i;
    std::vector<std::pair<size_t, size_t>> ends;  // the boxes of each arrow
    for (const Edge& edge : diagram.edges) ends.push_back({index[edge.from], index[edge.to]});
    // Back edges (those that close a loop) are found by a walk in reading order; the rest set each box's rank. The walk
    // keeps its own list of where it is: a chain of boxes can be as long as the reply.
    std::vector<std::vector<size_t>> out(count);
    for (size_t e = 0; e < ends.size(); e++) out[ends[e].first].push_back(e);
    std::vector<bool> back(ends.size(), false);
    std::vector<int> state(count, 0);
    std::vector<size_t> left;  // boxes in the order the walk left them: each after every box it leads to
    for (size_t v = 0; v < count; v++) {
        if (state[v] != 0) continue;
        std::vector<std::pair<size_t, size_t>> trail = {{v, 0}};  // a box and the next of its arrows
        state[v] = 1;
        while (!trail.empty()) {
            const size_t box = trail.back().first;
            if (trail.back().second == out[box].size()) {
                state[box] = 2;
                left.push_back(box);
                trail.pop_back();
                continue;
            }
            const size_t e = out[box][trail.back().second++], w = ends[e].second;
            if (state[w] == 1) back[e] = true;
            else if (state[w] == 0) {
                state[w] = 1;
                trail.push_back({w, 0});
            }
        }
    }
    std::vector<int> rank(count, 0);
    for (auto box = left.rbegin(); box != left.rend(); ++box) {
        for (size_t e : out[*box]) {
            if (!back[e]) rank[ends[e].second] = std::max(rank[ends[e].second], rank[*box] + 1);
        }
    }
    const int ranks = *std::max_element(rank.begin(), rank.end()) + 1;
    std::vector<double> width(count), height(count);
    for (size_t i = 0; i < count; i++) {
        const Node& node = diagram.nodes[i];
        const double words = text_width(clip(node.label, 40), 12, true);
        width[i] = std::max(96.0, words + 32);
        height[i] = node.shape == "diamond" ? 52 : 40;
        if (node.shape == "diamond") width[i] += 24;
        if (node.shape == "circle") width[i] = height[i] = std::max(56.0, words + 24);
    }
    const bool across = diagram.direction == "LR" || diagram.direction == "RL";
    std::vector<std::vector<size_t>> layers(static_cast<size_t>(ranks));
    for (size_t i = 0; i < count; i++) layers[static_cast<size_t>(rank[i])].push_back(i);
    // The gap after each rank leaves room for the widest label of an edge that crosses it.
    std::vector<double> gap(static_cast<size_t>(ranks), across ? 96 : 56);
    for (size_t e = 0; e < diagram.edges.size(); e++) {
        if (back[e] || diagram.edges[e].label.empty()) continue;
        const size_t a = ends[e].first;
        // A bent edge's label sits on its last half, so the gap holds it twice over.
        const double need = across ? 2 * (text_width(diagram.edges[e].label, 11, false) + 14) : 56;
        gap[static_cast<size_t>(rank[a])] = std::max(gap[static_cast<size_t>(rank[a])], need);
    }
    // Along: each rank's extent; across: the stack of boxes in it.
    std::vector<double> along_size(static_cast<size_t>(ranks), 0), stack(static_cast<size_t>(ranks), 0);
    const double between = across ? 24 : 32;
    for (size_t r = 0; r < layers.size(); r++) {
        for (size_t i : layers[r]) {
            along_size[r] = std::max(along_size[r], across ? width[i] : height[i]);
            stack[r] += (across ? height[i] : width[i]) + (stack[r] > 0 ? between : 0);
        }
    }
    const double tallest = *std::max_element(stack.begin(), stack.end());
    const double margin = 20;
    std::vector<double> x(count), y(count);  // top-left corners
    double along = margin;
    for (size_t r = 0; r < layers.size(); r++) {
        double across_at = margin + (tallest - stack[r]) / 2;
        for (size_t i : layers[r]) {
            if (across) {
                x[i] = along + (along_size[r] - width[i]) / 2;
                y[i] = across_at;
                across_at += height[i] + between;
            } else {
                y[i] = along + (along_size[r] - height[i]) / 2;
                x[i] = across_at;
                across_at += width[i] + between;
            }
        }
        along += along_size[r] + (r + 1 < layers.size() ? gap[r] : 0);
    }
    double extent_along = along + margin, extent_across = tallest + 2 * margin;
    // Right-to-left and bottom-to-top are mirrored.
    if (diagram.direction == "RL") {
        for (size_t i = 0; i < count; i++) x[i] = extent_along - x[i] - width[i];
    } else if (diagram.direction == "BT") {
        for (size_t i = 0; i < count; i++) y[i] = extent_along - y[i] - height[i];
    }
    double total_w = across ? extent_along : extent_across, total_h = across ? extent_across : extent_along;
    // Back edges go round the boxes: under them left to right, or at their right top to bottom.
    double detour = across ? total_h - margin + 2 : total_w - margin + 2;
    std::vector<Shape> edges, labels;
    std::vector<std::string> said;
    for (size_t e = 0; e < diagram.edges.size(); e++) {
        const Edge& edge = diagram.edges[e];
        const auto [a, b] = ends[e];
        const double ax = x[a] + width[a] / 2, ay = y[a] + height[a] / 2, bx = x[b] + width[b] / 2, by = y[b] + height[b] / 2;
        std::vector<std::pair<double, double>> points;
        Shape label;
        bool has_label = !edge.label.empty();
        if (!back[e] && a != b) {
            if (across) {
                const bool forward = bx >= ax;
                const double x1 = forward ? x[a] + width[a] : x[a], x2 = forward ? x[b] - 4 : x[b] + width[b] + 4;
                if (std::fabs(ay - by) < 1) points = {{x1, ay}, {x2, by}};
                else {
                    const double mid = (x1 + x2) / 2;
                    points = {{x1, ay}, {mid, ay}, {mid, by}, {x2, by}};
                }
                // On the segment that reaches the box, so edges that leave one box together keep their labels apart.
                label = points.size() == 2 ? text_shape(edge.label, (x1 + x2) / 2, ay - 7, 11, Ink::Muted, 1) : text_shape(edge.label, points[2].first + 6, by - 7, 11, Ink::Muted, 0);
            } else {
                const bool down = by >= ay;
                const double y1 = down ? y[a] + height[a] : y[a], y2 = down ? y[b] - 4 : y[b] + height[b] + 4;
                if (std::fabs(ax - bx) < 1) points = {{ax, y1}, {bx, y2}};
                else {
                    const double mid = (y1 + y2) / 2;
                    points = {{ax, y1}, {ax, mid}, {bx, mid}, {bx, y2}};
                }
                label = points.size() == 2 ? text_shape(edge.label, ax + 8, (y1 + y2) / 2 + 4, 11, Ink::Muted, 0) : text_shape(edge.label, bx + 8, (points[2].second + y2) / 2 + 4, 11, Ink::Muted, 0);
            }
        } else if (across) {
            detour += 22;
            points = {{ax, y[a] + height[a]}, {ax, detour}, {bx, detour}, {bx, y[b] + height[b] + 4}};
            label = text_shape(edge.label, (ax + bx) / 2, detour + 14, 11, Ink::Muted, 1);
            total_h = std::max(total_h, detour + (has_label ? 22 : 10));
        } else {
            detour += 22;
            points = {{x[a] + width[a], ay}, {detour, ay}, {detour, by}, {x[b] + width[b] + 4, by}};
            label = text_shape(edge.label, detour + 6, (ay + by) / 2 + 4, 11, Ink::Muted, 0);
            total_w = std::max(total_w, detour + (has_label ? text_width(edge.label, 11, false) + 16 : 10));
        }
        Shape line = line_shape(points, Ink::Edge, edge.thick ? 2.4 : 1.4, edge.arrow, edge.dashed);
        edges.push_back(line);
        if (has_label) labels.push_back(label);
        said.push_back(diagram.nodes[a].label + " to " + diagram.nodes[b].label + (edge.label.empty() ? "" : " (" + edge.label + ")"));
    }
    for (const Shape& line : edges) drawing.shapes.push_back(line);
    for (size_t i = 0; i < count; i++) {
        const Node& node = diagram.nodes[i];
        if (node.shape == "diamond") {
            Shape diamond;
            diamond.type = Shape::Type::Polygon;
            diamond.ink = Ink::Node;
            const double cx = x[i] + width[i] / 2, cy = y[i] + height[i] / 2;
            diamond.points = {{cx, y[i]}, {x[i] + width[i], cy}, {cx, y[i] + height[i]}, {x[i], cy}};
            drawing.shapes.push_back(diamond);
        } else {
            drawing.shapes.push_back(rect_shape(x[i], y[i], width[i], height[i], node.shape == "round" ? height[i] / 2 : node.shape == "circle" ? width[i] / 2 : 8, Ink::Node));
        }
        drawing.shapes.push_back(text_shape(clip(node.label, 40), x[i] + width[i] / 2, y[i] + height[i] / 2 + 4, 12, Ink::Text, 1, true));
    }
    for (const Shape& label : labels) drawing.shapes.push_back(label);
    drawing.width = total_w;
    drawing.height = total_h;
    drawing.description = "Diagram: " + (said.empty() ? join([&] { std::vector<std::string> names; for (const Node& node : diagram.nodes) names.push_back(node.label); return names; }(), ", ") : join(said, "; "));
    return drawing;
}

// ---- whether a block can be drawn ----

bool paintable(const Drawing& drawing) {
    const auto near = [](double value) { return std::isfinite(value) && std::fabs(value) < 1e6; };
    if (drawing.shapes.empty() || !(drawing.width > 0 && drawing.width <= kWidest && drawing.height > 0 && drawing.height <= kTallest)) return false;
    return std::all_of(drawing.shapes.begin(), drawing.shapes.end(), [&](const Shape& shape) {
        return near(shape.x) && near(shape.y) && near(shape.w) && near(shape.h) && near(shape.radius) && near(shape.start) && near(shape.end) &&
               std::all_of(shape.points.begin(), shape.points.end(), [&](const auto& point) { return near(point.first) && near(point.second); });
    });
}

std::optional<Chart> drawable_chart(const std::string& source) {
    std::string problem;
    std::optional<Chart> chart = parse_chart(source, problem);
    if (chart && !paintable(draw_chart(*chart, 720, 170))) chart.reset();
    return chart;
}

std::optional<Drawing> drawable_diagram(const std::string& source) {
    const Diagram diagram = parse_mermaid(source);
    if (diagram.kind.empty() || !diagram.problem.empty()) return std::nullopt;
    Drawing drawing = draw_diagram(diagram);
    if (!paintable(drawing)) return std::nullopt;
    return drawing;
}

std::optional<TableData> readable_table(const std::string& block) {
    std::vector<TableData> found = tables::find(block);
    // Lines left over are rows that don't fit the header, except past the most rows a table is read with.
    if (found.size() != 1 || (found.front().rows.size() < tables::kMostRows && !trim(tables::prose(block)).empty())) return std::nullopt;
    return std::move(found.front());
}

bool meant_as_table(const std::string& block) {
    const std::vector<std::string> lines = split(block, '\n');
    return std::any_of(lines.begin(), lines.end(), [](const std::string& line) {
        const std::string text = trim(line);
        return starts_with(text, "|") && text.find('-') != std::string::npos && text.find_first_not_of("|-: ") == std::string::npos;
    });
}

const char* undrawn_note(const std::string& language, const std::string& source) { return language == "mermaid" && parse_mermaid(source).problem == kNotDrawn ? kNotDrawn : kUndrawn; }

// ---- long lines ----

bool unbroken(const std::string& text) {
    size_t stretch = 0;
    for (const char character : text) {
        const auto byte = static_cast<unsigned char>(character);
        // A space or a new line; or the first byte of a character from U+3000 on: Chinese, Japanese and Korean, where a
        // line can break after most characters.
        if (byte <= ' ' || byte >= 0xE3) stretch = 0;
        else if ((byte & 0xC0) != 0x80 && ++stretch > kLongestStretch) return true;
    }
    return false;
}

// ---- code ----

namespace {

const rx::regex& path_token() {
    static const rx::regex pattern(R"((?:^|[\s`'"(])((?:\.{0,2}/)?(?:[\w.@-]+/)*[\w.@-]*\.[A-Za-z0-9]{1,8})(?::(\d+)(?:[-–](\d+))?)?(?=$|[\s`'"),:;]))");
    return pattern;
}

/// The first and last line two groups of a match name. A number too long to be one, such as the time in a log's name,
/// leaves the file without lines.
void lines_of(const rx::smatch& match, size_t group, CodeInfo& info) {
    info.first = match[group].matched ? whole_number(match[group].str()).value_or(0) : 0;
    info.last = match[group + 1].matched ? whole_number(match[group + 1].str()).value_or(info.first) : info.first;
    if (info.first == 0) info.last = 0;
}

std::string language_of_path(const std::string& path) {
    const size_t dot = path.find_last_of('.');
    if (dot == std::string::npos) return "";
    const std::string ext = to_lower(path.substr(dot + 1));
    static const std::map<std::string, std::string> names = {{"js", "js"}, {"mjs", "js"}, {"cjs", "js"}, {"jsx", "jsx"}, {"ts", "ts"}, {"tsx", "tsx"}, {"py", "python"}, {"rb", "ruby"},
                                                             {"go", "go"}, {"rs", "rust"}, {"java", "java"}, {"kt", "kotlin"}, {"swift", "swift"}, {"c", "c"}, {"h", "c"}, {"cc", "cpp"},
                                                             {"cpp", "cpp"}, {"hpp", "cpp"}, {"cs", "csharp"}, {"sh", "sh"}, {"bash", "sh"}, {"html", "html"}, {"htm", "html"}, {"css", "css"},
                                                             {"scss", "css"}, {"json", "json"}, {"yaml", "yaml"}, {"yml", "yaml"}, {"toml", "toml"}, {"sql", "sql"}, {"md", "markdown"}, {"xml", "xml"},
                                                             {"lua", "lua"}, {"php", "php"}};
    const auto found = names.find(ext);
    return found == names.end() ? ext : found->second;
}

}  // namespace

std::string CodeInfo::label() const {
    if (!path.empty()) {
        if (first > 0 && last > first) return path + " · lines " + std::to_string(first) + "–" + std::to_string(last);
        if (first > 0) return path + " · line " + std::to_string(first);
        return path;
    }
    return language.empty() ? "Code" : language;
}

CodeInfo code_info(const std::string& fence, const std::string& line_before) {
    CodeInfo info;
    std::string rest = trim(fence);
    while (!rest.empty() && (rest.front() == '`' || rest.front() == '~')) rest.erase(rest.begin());
    rest = trim(rest);
    const auto take_path = [&](const std::string& token) {
        std::string value = token;
        rx::smatch match;
        static const rx::regex lines(R"(^(.*?)(?::|#L)(\d+)(?:[-–]L?(\d+))?$)");
        if (rx::regex_match(value, match, lines)) {
            // The match points into `value`, so its lines are read before that changes.
            lines_of(match, 2, info);
            value = match[1].str();
        }
        info.path = value;
    };
    for (const std::string& word : split(rest, ' ', false)) {
        const std::string token = trim(word);
        if (token.empty()) continue;
        const size_t equals = token.find('=');
        if (equals != std::string::npos) {
            const std::string key = to_lower(token.substr(0, equals));
            std::string value = token.substr(equals + 1);
            if (value.size() >= 2 && (value.front() == '"' || value.front() == '\'')) value = value.substr(1, value.size() - 2);
            if (key == "path" || key == "file" || key == "title" || key == "filename") take_path(value);
            continue;
        }
        if (token.front() == '{') continue;
        const bool looks_path = token.find('/') != std::string::npos || rx::regex_search(token, rx::regex(R"(\.[A-Za-z0-9]{1,8}(:\d+(-\d+)?)?$)"));
        if (info.language.empty() && !looks_path) info.language = to_lower(token);
        else if (info.path.empty() && looks_path) take_path(token);
    }
    if (info.path.empty()) {
        // "In `src/checkout.js` (lines 18–22):" on the line before the fence.
        const std::string line = trim(line_before);
        if (!line.empty() && line.back() == ':') {
            rx::smatch match;
            if (rx::regex_search(line, match, path_token())) {
                info.path = match[1].str();
                lines_of(match, 2, info);
                static const rx::regex lines(R"(\blines?\s+(\d+)(?:\s*[-–]\s*(\d+))?)", rx::regex::icase);
                rx::smatch range;
                if (info.first == 0 && rx::regex_search(line, range, lines)) lines_of(range, 1, info);
            }
        }
    }
    if (starts_with(info.path, "./")) info.path = info.path.substr(2);
    if (info.language.empty() && !info.path.empty()) info.language = language_of_path(info.path);
    return info;
}

std::string fence_body(const std::string& text) {
    std::vector<std::string> lines = split(replace_all(text, "\r\n", "\n"), '\n');
    if (!lines.empty() && (starts_with(trim(lines.front()), "```") || starts_with(trim(lines.front()), "~~~"))) lines.erase(lines.begin());
    while (!lines.empty() && trim(lines.back()).empty()) lines.pop_back();
    if (!lines.empty() && (starts_with(trim(lines.back()), "```") || starts_with(trim(lines.back()), "~~~"))) lines.pop_back();
    return join(lines, "\n");
}

std::string fence_language(const std::string& block) {
    const std::string first = trim(split(replace_all(block, "\r\n", "\n"), '\n').front());
    std::string rest = first;
    while (!rest.empty() && (rest.front() == '`' || rest.front() == '~')) rest.erase(rest.begin());
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    return words.empty() ? "" : to_lower(trim(words[0]));
}

std::vector<std::vector<Piece>> highlight(const std::string& code, const std::string& given) {
    const std::string language = to_lower(given);
    static const std::set<std::string> script = {"js", "jsx", "ts", "tsx", "javascript", "typescript", "mjs", "node"};
    static const std::set<std::string> python = {"py", "python", "python3"};
    static const std::set<std::string> shell = {"sh", "bash", "shell", "zsh", "console", "fish"};
    static const std::set<std::string> hashes = {"py", "python", "python3", "sh", "bash", "shell", "zsh", "console", "fish", "yaml", "yml", "toml", "ruby", "rb", "r", "perl", "dockerfile", "makefile"};
    static const std::set<std::string> markup = {"html", "xml", "svg", "vue"};
    static const std::set<std::string> js_words = {"break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "export", "extends", "finally", "for",
                                                   "function", "if", "import", "in", "instanceof", "let", "new", "return", "super", "switch", "this", "throw", "try", "typeof", "var", "void",
                                                   "while", "with", "yield", "async", "await", "of", "from", "as", "interface", "type", "enum", "implements", "private", "public", "protected",
                                                   "readonly", "static", "null", "undefined", "true", "false"};
    static const std::set<std::string> py_words = {"and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del", "elif", "else", "except", "False", "finally", "for",
                                                   "from", "global", "if", "import", "in", "is", "lambda", "None", "nonlocal", "not", "or", "pass", "raise", "return", "True", "try", "while",
                                                   "with", "yield", "self"};
    static const std::set<std::string> sh_words = {"if", "then", "else", "elif", "fi", "for", "while", "do", "done", "case", "esac", "function", "in", "return", "export", "local", "echo", "cd", "exit", "set"};
    static const std::set<std::string> sql_words = {"select", "from", "where", "insert", "into", "update", "delete", "join", "left", "right", "inner", "outer", "on", "group", "by", "order",
                                                    "having", "limit", "as", "and", "or", "not", "null", "create", "table", "values", "set", "distinct", "count", "sum", "avg", "union", "drop", "alter", "index"};
    static const std::set<std::string> c_words = {"auto", "bool", "break", "case", "catch", "char", "class", "const", "constexpr", "continue", "default", "delete", "do", "double", "else", "enum",
                                                  "explicit", "extern", "false", "float", "for", "friend", "if", "inline", "int", "long", "namespace", "new", "nullptr", "null", "operator", "private",
                                                  "protected", "public", "return", "short", "signed", "sizeof", "static", "struct", "switch", "template", "this", "throw", "true", "try", "typedef",
                                                  "typename", "union", "unsigned", "using", "virtual", "void", "volatile", "while", "fn", "let", "mut", "impl", "pub", "use", "mod", "match", "self",
                                                  "Self", "trait", "where", "func", "package", "var", "go", "defer", "chan", "map", "range", "select", "type", "interface", "import", "string", "val",
                                                  "fun", "override", "object", "when", "is", "in", "internal", "guard", "extension", "protocol", "final", "extends", "implements", "abstract", "async", "await"};
    static const std::set<std::string> json_words = {"true", "false", "null"};
    const std::set<std::string>* words = &c_words;
    if (script.count(language)) words = &js_words;
    else if (python.count(language)) words = &py_words;
    else if (shell.count(language)) words = &sh_words;
    else if (language == "sql") words = &sql_words;
    else if (language == "json" || language == "yaml" || language == "yml" || language == "toml") words = &json_words;
    const bool lower_words = language == "sql";
    const bool hash_comments = hashes.count(language) > 0;
    const bool slash_comments = !hash_comments && !markup.count(language) && language != "sql" && language != "json" && language != "css" && language != "scss" && language != "markdown" && language != "md";
    const bool block_comments = !hash_comments && language != "sql" && language != "json" && !markup.count(language) && language != "markdown" && language != "md";
    const bool is_markup = markup.count(language) > 0;
    std::vector<std::vector<Piece>> lines;
    bool in_block = false;  // inside /* */ or <!-- -->
    for (const std::string& line : split(replace_all(code, "\r\n", "\n"), '\n')) {
        std::vector<Piece> pieces;
        const auto add = [&](Token kind, const std::string& text) {
            if (text.empty()) return;
            if (!pieces.empty() && pieces.back().kind == kind) pieces.back().text += text;
            else pieces.push_back({kind, text});
        };
        size_t at = 0;
        while (at < line.size()) {
            if (in_block) {
                const std::string close = is_markup ? "-->" : "*/";
                const size_t end = line.find(close, at);
                if (end == std::string::npos) { add(Token::Comment, line.substr(at)); at = line.size(); break; }
                add(Token::Comment, line.substr(at, end + close.size() - at));
                at = end + close.size();
                in_block = false;
                continue;
            }
            const char c = line[at];
            if (is_markup && line.compare(at, 4, "<!--") == 0) { in_block = true; continue; }
            if (block_comments && line.compare(at, 2, "/*") == 0) {
                add(Token::Comment, "/*");
                at += 2;
                in_block = true;
                continue;
            }
            if ((slash_comments && line.compare(at, 2, "//") == 0) || (hash_comments && c == '#' && (at == 0 || std::isspace(static_cast<unsigned char>(line[at - 1])))) ||
                (language == "sql" && line.compare(at, 2, "--") == 0)) {
                add(Token::Comment, line.substr(at));
                break;
            }
            if (c == '"' || c == '\'' || (c == '`' && !is_markup)) {
                size_t end = at + 1;
                while (end < line.size() && line[end] != c) end += line[end] == '\\' ? 2 : 1;
                end = std::min(end + 1, line.size());
                add(Token::String, line.substr(at, end - at));
                at = end;
                continue;
            }
            if (is_markup && c == '<') {
                size_t end = at + 1;
                if (end < line.size() && line[end] == '/') end++;
                while (end < line.size() && (std::isalnum(static_cast<unsigned char>(line[end])) || line[end] == '-')) end++;
                add(Token::Plain, line.substr(at, 1));
                add(Token::Keyword, line.substr(at + 1, end - at - 1));
                at = end;
                continue;
            }
            if (std::isdigit(static_cast<unsigned char>(c)) && (at == 0 || !(std::isalnum(static_cast<unsigned char>(line[at - 1])) || line[at - 1] == '_'))) {
                size_t end = at;
                while (end < line.size() && (std::isalnum(static_cast<unsigned char>(line[end])) || line[end] == '.' || line[end] == '_')) end++;
                add(Token::Number, line.substr(at, end - at));
                at = end;
                continue;
            }
            if (std::isalpha(static_cast<unsigned char>(c)) || c == '_' || c == '$') {
                size_t end = at;
                while (end < line.size() && (std::isalnum(static_cast<unsigned char>(line[end])) || line[end] == '_' || line[end] == '$')) end++;
                const std::string word = line.substr(at, end - at);
                const std::string key = lower_words ? to_lower(word) : word;
                if (!is_markup && words->count(key)) add(Token::Keyword, word);
                else if (!is_markup && end < line.size() && line[end] == '(') add(Token::Name, word);
                else add(Token::Plain, word);
                at = end;
                continue;
            }
            add(Token::Plain, std::string(1, c));
            at++;
        }
        lines.push_back(std::move(pieces));
    }
    return lines;
}

// ---- pictures and files ----

namespace {
const rx::regex& image_pattern() {
    static const rx::regex pattern(R"(!\[([^\]]*)\]\(\s*<?([^)\s>]+)>?(?:\s+"[^"]*")?\s*\))");
    return pattern;
}
}  // namespace

std::vector<Picture> pictures(const std::string& text) {
    std::vector<Picture> found;
    for (auto it = rx::sregex_iterator(text.begin(), text.end(), image_pattern()); it != rx::sregex_iterator(); ++it) found.push_back({trim((*it)[1].str()), trim((*it)[2].str())});
    return found;
}

std::string without_pictures(const std::string& text) { return trim(rx::regex_replace(text, image_pattern(), "")); }

std::string file_badge(const std::string& path) {
    const size_t dot = path.find_last_of('.');
    if (dot == std::string::npos) return "";
    const std::string ext = to_lower(path.substr(dot + 1));
    static const std::set<std::string> kinds = {"html", "htm", "pdf", "png", "jpg", "jpeg", "gif", "webp", "svg", "csv"};
    if (!kinds.count(ext)) return "";
    return ext == "htm" ? "html" : ext == "jpeg" ? "jpg" : ext;
}

bool opens_in_preview(const std::string& path) { return file_badge(path) == "html"; }

std::string more_in_changes(size_t files) {
    return files > kResultFileRows ? std::to_string(files - kResultFileRows) + (files - kResultFileRows == 1 ? " more file" : " more files") : "";
}

std::vector<std::string> named_files(const std::string& text) {
    static const rx::regex pattern(R"((^|[\s`(\["'])((?:[\w.@-]+/)*[\w@-][\w.@-]*\.(?:html?|pdf|png|jpe?g|gif|webp|svg|csv))(?=$|[\s`)\]"',:;!?]|\.(?:\s|$)))", rx::regex::icase);
    std::vector<std::string> found;
    for (auto it = rx::sregex_iterator(text.begin(), text.end(), pattern); it != rx::sregex_iterator(); ++it) {
        const std::string path = (*it)[2].str();
        const size_t at = static_cast<size_t>(it->position(2));
        if (at >= 3 && text.compare(at - 3, 3, "://") == 0) continue;
        if (at >= 1 && text[at - 1] == '/') continue;
        if (std::find(found.begin(), found.end(), path) == found.end()) found.push_back(path);
    }
    return found;
}

// ---- inline Markdown ----

namespace {

bool word_char(char c) { return std::isalnum(static_cast<unsigned char>(c)) || (static_cast<unsigned char>(c) & 0x80); }

void parse_inline(const std::string& text, Span style, std::vector<Span>& out) {
    std::string plain;
    const auto flush = [&] {
        if (plain.empty()) return;
        Span span = style;
        span.text = plain;
        if (!out.empty() && out.back().bold == span.bold && out.back().italic == span.italic && out.back().code == span.code && out.back().link == span.link) out.back().text += plain;
        else out.push_back(span);
        plain.clear();
    };
    // Once no closing mark was found, a later opening one has none either: a long line is not searched again for each.
    bool star_closes = true, line_closes = true, link_closes = true;
    size_t at = 0;
    while (at < text.size()) {
        const char c = text[at];
        if (c == '\\' && at + 1 < text.size() && std::ispunct(static_cast<unsigned char>(text[at + 1]))) {
            plain += text[at + 1];
            at += 2;
            continue;
        }
        if (c == '`') {
            const size_t end = text.find('`', at + 1);
            if (end != std::string::npos && end > at + 1) {
                flush();
                Span span = style;
                span.code = true;
                span.text = text.substr(at + 1, end - at - 1);
                out.push_back(span);
                at = end + 1;
                continue;
            }
        }
        if ((c == '*' || c == '_') && text.compare(at, 2, std::string(2, c)) == 0) {
            const size_t end = text.find(std::string(2, c), at + 2);
            const bool opens = at + 2 < text.size() && text[at + 2] != ' ' && (c == '*' || at == 0 || !word_char(text[at - 1]));
            if (opens && end != std::string::npos && end > at + 2 && text[end - 1] != ' ') {
                flush();
                Span inner = style;
                inner.bold = true;
                parse_inline(text.substr(at + 2, end - at - 2), inner, out);
                at = end + 2;
                continue;
            }
        }
        if (c == '*' || c == '_') {
            bool& closes_again = c == '*' ? star_closes : line_closes;
            const bool opens = closes_again && at + 1 < text.size() && text[at + 1] != ' ' && text[at + 1] != c && (c == '*' || at == 0 || !word_char(text[at - 1]));
            if (opens) {
                size_t end = at + 1;
                while ((end = text.find(c, end)) != std::string::npos) {
                    const bool closes = text[end - 1] != ' ' && (end + 1 >= text.size() || text[end + 1] != c) && (c == '*' || end + 1 >= text.size() || !word_char(text[end + 1]));
                    if (closes) break;
                    end += text.compare(end, 2, std::string(2, c)) == 0 ? 2 : 1;
                }
                closes_again = end != std::string::npos;
                if (end != std::string::npos && end > at + 1) {
                    flush();
                    Span inner = style;
                    inner.italic = true;
                    parse_inline(text.substr(at + 1, end - at - 1), inner, out);
                    at = end + 1;
                    continue;
                }
            }
        }
        if (c == '[' && style.link.empty() && link_closes) {
            const size_t close = text.find("](", at + 1);
            const size_t end = close == std::string::npos ? std::string::npos : text.find(')', close + 2);
            link_closes = end != std::string::npos;
            if (end != std::string::npos && text.find('[', at + 1) > close) {
                const std::string address = trim(text.substr(close + 2, end - close - 2));
                if (!address.empty() && address.find(' ') == std::string::npos) {
                    flush();
                    Span inner = style;
                    inner.link = address;
                    parse_inline(text.substr(at + 1, close - at - 1), inner, out);
                    at = end + 1;
                    continue;
                }
            }
        }
        plain += c;
        at++;
    }
    flush();
}

}  // namespace

std::vector<Span> inline_spans(const std::string& text) {
    std::vector<Span> out;
    parse_inline(text, Span{}, out);
    return out;
}

std::string plain_inline(const std::string& text) {
    std::string out;
    for (const Span& span : inline_spans(text)) out += span.text;
    return out;
}

// ---- tables ----

bool numeric_column(const TableData& table, size_t column) {
    bool any = false;
    for (const auto& row : table.rows) {
        if (column >= row.size()) return false;
        const std::string cell = trim(plain_inline(row[column]));
        if (cell.empty() || cell == "—" || cell == "-") continue;
        if (!tables::number(cell)) return false;
        any = true;
    }
    return any;
}

std::string table_markdown(const TableData& table) {
    const auto line = [](const std::vector<std::string>& cells) {
        std::string text = "|";
        for (const std::string& cell : cells) text += " " + replace_all(cell, "|", "\\|") + " |";
        return text;
    };
    std::string text = line(table.headers) + "\n|";
    for (size_t column = 0; column < table.headers.size(); column++) text += numeric_column(table, column) ? " ---: |" : " --- |";
    for (const auto& row : table.rows) text += "\n" + line(row);
    return text;
}

std::string table_csv(const TableData& table) {
    const auto cell = [](const std::string& raw) {
        const std::string text = plain_inline(raw);
        if (text.find_first_of(",\"\n") == std::string::npos) return text;
        return "\"" + replace_all(text, "\"", "\"\"") + "\"";
    };
    const auto line = [&](const std::vector<std::string>& cells) {
        std::vector<std::string> out;
        for (const std::string& text : cells) out.push_back(cell(text));
        return join(out, ",");
    };
    std::string text = line(table.headers);
    for (const auto& row : table.rows) text += "\n" + line(row);
    return text + "\n";
}

namespace {

/// A cell's words without markers, with which bytes are bold.
struct PlainCell {
    std::string text;
    std::vector<bool> bold;
};
PlainCell plain_cell(const std::string& raw) {
    PlainCell cell;
    for (const Span& span : inline_spans(raw)) {
        cell.text += span.text;
        cell.bold.insert(cell.bold.end(), span.text.size(), span.bold);
    }
    return cell;
}

/// Where a cell's lines start and end (byte ranges), at most `columns` characters each: broken at spaces, and inside
/// a word only when the word alone is longer than a line.
std::vector<std::pair<size_t, size_t>> wrap_ranges(const std::string& text, size_t columns) {
    std::vector<std::pair<size_t, size_t>> lines;
    if (text.empty() || columns == 0) return {{0, text.size()}};
    const auto char_end = [&](size_t at) {
        at++;
        while (at < text.size() && (static_cast<unsigned char>(text[at]) & 0xC0) == 0x80) at++;
        return at;
    };
    size_t start = 0;
    while (start < text.size()) {
        while (start < text.size() && text[start] == ' ') start++;
        if (start >= text.size()) break;
        size_t at = start, count = 0, last_space = std::string::npos;
        while (at < text.size() && count < columns) {
            if (text[at] == ' ') last_space = at;
            at = char_end(at);
            count++;
        }
        if (at >= text.size()) {
            lines.push_back({start, text.size()});
            break;
        }
        if (text[at] == ' ') {
            lines.push_back({start, at});
            start = at;
            continue;
        }
        if (last_space != std::string::npos && last_space > start) {
            size_t end = last_space;
            while (end > start && text[end - 1] == ' ') end--;
            lines.push_back({start, end});
            start = last_space;
            continue;
        }
        lines.push_back({start, at});
        start = at;
    }
    if (lines.empty()) lines.push_back({0, 0});
    return lines;
}

}  // namespace

std::vector<std::string> table_lines(const TableData& table, bool rules, int width, bool styled, const std::string& escape) {
    const size_t columns = table.headers.size();
    if (columns == 0) return {};
    std::vector<PlainCell> heads;
    std::vector<std::vector<PlainCell>> body;
    for (const std::string& head : table.headers) heads.push_back(plain_cell(head));
    for (const auto& row : table.rows) {
        std::vector<PlainCell> cells;
        for (size_t c = 0; c < columns; c++) cells.push_back(plain_cell(c < row.size() ? row[c] : ""));
        body.push_back(std::move(cells));
    }
    std::vector<size_t> widths(columns, 0);
    std::vector<bool> numbers(columns, false);
    for (size_t c = 0; c < columns; c++) {
        widths[c] = utf8_length(heads[c].text);
        numbers[c] = numeric_column(table, c);
        for (const auto& row : body) widths[c] = std::max(widths[c], utf8_length(row[c].text));
    }
    // Too wide for the terminal: numbers keep their width, and the widest text columns give way until it fits.
    if (width > 0) {
        const size_t overhead = rules ? 3 * columns + 1 : 2 * (columns - 1);
        const size_t room = static_cast<size_t>(width) > overhead ? static_cast<size_t>(width) - overhead : 0;
        size_t fixed = 0, text_total = 0, widest = 0;
        for (size_t c = 0; c < columns; c++) {
            if (numbers[c]) fixed += widths[c];
            else {
                text_total += widths[c];
                widest = std::max(widest, widths[c]);
            }
        }
        if (fixed + text_total > room && text_total > 0) {
            const size_t text_room = room > fixed ? room - fixed : 0;
            const auto used = [&](size_t limit) {
                size_t sum = 0;
                for (size_t c = 0; c < columns; c++) sum += numbers[c] ? 0 : std::min(widths[c], limit);
                return sum;
            };
            size_t cap = widest;
            while (cap > 1 && used(cap) > text_room) cap--;
            cap = std::max<size_t>(cap, 6);
            for (size_t c = 0; c < columns; c++) {
                if (!numbers[c]) widths[c] = std::min(widths[c], cap);
            }
        }
    }
    const auto cell_lines = [&](const PlainCell& cell, size_t c, bool head) {
        std::vector<std::string> out;
        const auto ranges = numbers[c] && !head ? std::vector<std::pair<size_t, size_t>>{{0, cell.text.size()}} : wrap_ranges(cell.text, widths[c]);
        for (const auto& [start, end] : ranges) {
            std::string shown;
            bool on = false;
            for (size_t i = start; i < end; i++) {
                const bool want = styled && (head || cell.bold[i]);
                if (want != on) {
                    shown += escape + (want ? "[1m" : "[22m");
                    on = want;
                }
                shown += cell.text[i];
            }
            if (on) shown += escape + "[22m";
            const size_t length = utf8_length(cell.text.substr(start, end - start));
            const std::string space(widths[c] > length ? widths[c] - length : 0, ' ');
            out.push_back(numbers[c] ? space + shown : shown + space);
        }
        return out;
    };
    std::vector<std::string> lines;
    const auto add_row = [&](const std::vector<PlainCell>& cells, bool head) {
        std::vector<std::vector<std::string>> parts;
        size_t height = 1;
        for (size_t c = 0; c < columns; c++) {
            parts.push_back(cell_lines(cells[c], c, head));
            height = std::max(height, parts.back().size());
        }
        for (size_t line = 0; line < height; line++) {
            std::vector<std::string> pieces;
            for (size_t c = 0; c < columns; c++) pieces.push_back(line < parts[c].size() ? parts[c][line] : std::string(widths[c], ' '));
            lines.push_back(rules ? "│ " + join(pieces, " │ ") + " │" : join(pieces, "  "));
        }
    };
    const auto rule = [&](const char* left, const char* middle, const char* right) {
        std::string text = left;
        for (size_t c = 0; c < columns; c++) {
            for (size_t i = 0; i < widths[c] + 2; i++) text += "─";
            text += c + 1 < columns ? middle : right;
        }
        return text;
    };
    if (rules) lines.push_back(rule("┌", "┬", "┐"));
    add_row(heads, true);
    if (rules) lines.push_back(rule("├", "┼", "┤"));
    for (const auto& row : body) add_row(row, false);
    if (rules) lines.push_back(rule("└", "┴", "┘"));
    return lines;
}

TableData sorted(const TableData& table, size_t column, bool descending) {
    TableData result = table;
    if (column >= table.headers.size()) return result;
    const bool numbers = numeric_column(table, column);
    std::stable_sort(result.rows.begin(), result.rows.end(), [&](const std::vector<std::string>& a, const std::vector<std::string>& b) {
        const std::string& left = column < a.size() ? a[column] : "";
        const std::string& right = column < b.size() ? b[column] : "";
        bool less;
        const std::string a_words = plain_inline(left), b_words = plain_inline(right);
        if (numbers) less = tables::number(a_words).value_or(-1e300) < tables::number(b_words).value_or(-1e300);
        else less = to_lower(a_words) < to_lower(b_words);
        if (descending) {
            bool more;
            if (numbers) more = tables::number(b_words).value_or(-1e300) < tables::number(a_words).value_or(-1e300);
            else more = to_lower(b_words) < to_lower(a_words);
            return more;
        }
        return less;
    });
    return result;
}

std::vector<TableData> tables(const std::string& text) { return tables::find(text); }

// ---- what a reply shows ----

std::vector<Visual> visuals(const std::string& reply) {
    std::vector<Visual> found;
    size_t charts = 0, tables_seen = 0, diagrams = 0, pictures_seen = 0, pages = 0;
    std::set<std::string> named;
    for (const live::Block& block : live::blocks(reply, true)) {
        if (block.kind == "code") {
            const std::string language = fence_language(block.text);
            const std::string body = fence_body(block.text);
            if (language == "chart") {
                const std::optional<Chart> chart = drawable_chart(body);
                if (chart) found.push_back({"chart", chart->title.empty() ? "Chart" : chart->title, body, charts});
                charts++;
            } else if (language == "mermaid") {
                if (drawable_diagram(body)) found.push_back({"diagram", "Diagram", body, diagrams});
                diagrams++;
            }
            continue;
        }
        if (block.kind == "table") {
            if (const std::optional<TableData> table = readable_table(block.text)) {
                const size_t rows = table->rows.size();
                found.push_back({"table", "Table · " + std::to_string(rows) + (rows == 1 ? " row" : " rows"), table_markdown(*table), tables_seen});
            }
            tables_seen++;
            continue;
        }
        for (const Picture& picture : pictures(block.text)) {
            found.push_back({"picture", picture.alt.empty() ? fs::path(picture.source).filename().string() : picture.alt, picture.source, pictures_seen++});
            named.insert(picture.source);
        }
        for (const std::string& path : named_files(without_pictures(block.text))) {
            if (named.count(path)) continue;
            named.insert(path);
            const std::string badge = file_badge(path);
            if (badge == "html" || badge == "pdf") found.push_back({"page", path, path, pages++});
        }
    }
    return found;
}

std::string slug(const std::string& title) {
    std::string out;
    for (unsigned char c : to_lower(title)) {
        if (std::isalnum(c)) out += static_cast<char>(c);
        else if (!out.empty() && out.back() != '-') out += '-';
        if (out.size() >= 60) break;
    }
    while (!out.empty() && out.back() == '-') out.pop_back();
    return out.empty() ? "chart" : out;
}

std::string saved_line(const std::string& kind, const std::string& title, const std::string& where) { return "▸ " + kind + " “" + title + "” saved to " + where; }

std::string save_svg(const Drawing& drawing, const std::string& title, const fs::path& root, const fs::path& folder, std::string& problem) {
    problem.clear();
    if (drawing.shapes.empty()) { problem = "there was nothing to draw"; return ""; }
    try {
        std::error_code failure;
        // A link that came with the project must not lead it elsewhere.
        const std::string inside = (fs::weakly_canonical(root) / "").string();
        if (!starts_with(fs::weakly_canonical(folder).string(), inside)) { problem = "its folder is a link that leads out of the project"; return ""; }
        fs::create_directories(folder, failure);
        const std::string content = svg(drawing);
        const std::string base = slug(title);
        fs::path path = folder / (base + ".svg");
        for (int n = 2; fs::exists(path, failure) && n < 100; n++) {
            if (read_file(path) == content) break;
            path = folder / (base + "-" + std::to_string(n) + ".svg");
        }
        write_file_atomic(path, content);
        const fs::path relative = fs::relative(path, root, failure);
        return failure || relative.empty() ? path.string() : relative.generic_string();
    } catch (const std::exception& error) {
        problem = error.what();
        return "";
    }
}

const char* const kPromptNote =
    "To show numbers as a chart, write a fenced block with the language chart that holds one JSON object, for example:\n"
    "```chart\n{\"kind\":\"bar\",\"title\":\"Revenue by month\",\"x\":[\"Jan\",\"Feb\",\"Mar\"],\"series\":[{\"name\":\"Revenue\",\"values\":[2600,3100,2900]}],\"unit\":\"$\"}\n```\n"
    "The kinds are bar, line, area, donut and number. For a flowchart or a sequence diagram, write a mermaid block.";

}  // namespace mason::visuals
