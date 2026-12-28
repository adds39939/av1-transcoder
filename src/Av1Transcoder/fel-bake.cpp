// Adds a Dolby Vision profile 7 enhancement layer to its base layer, which gives the full picture as 10-bit PQ.
//
//   fel-bake <base.y4m> <enhancement.y4m> <metadata.rpu>    writes a Y4M to standard output
//
// For every frame, the metadata says how to turn a base layer value into a 16-bit prediction, and an enhancement
// layer value into a correction to add to it (ETSI GS CCM 001).
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <fstream>
#include <future>
#include <iterator>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include <libdovi/rpu_parser.h>

using Plane = std::vector<uint16_t>;

constexpr int Codes = 1024;
constexpr int64_t One = 1 << 23; // Coefficients are fixed point with 23 fractional bits.

[[noreturn]] static void fail(const std::string& message)
{
    fprintf(stderr, "fel-bake: %s\n", message.c_str());
    fflush(stderr);
    _Exit(1);
}

struct Piece
{
    int order;
    int64_t coefficients[22];
};

struct Curve
{
    bool usesAllChannels;
    int pieces;
    int pivots[9];
    Piece piece[8];
    int64_t offset, limit, slope, threshold;

    int clampToRange(int value) const { return std::clamp(value, pivots[0], pivots[pieces]); }

    const Piece& pieceFor(int value) const
    {
        int i = 0;
        while (i < pieces - 1 && value >= pivots[i + 1])
        {
            i++;
        }

        return piece[i];
    }

    int predict(int value) const
    {
        const auto& p = pieceFor(value);
        int64_t sum = 0, power = 1;
        value = clampToRange(value);
        for (int i = 0; i <= p.order; i++)
        {
            sum += p.coefficients[i] * (power << (20 - 10 * i));
            power *= value;
        }

        return std::clamp<int64_t>(sum >> 27, 0, 65535);
    }

    // Chroma can depend on all three channels and their products, each raised to up to the third power.
    int predict(int own, int64_t y, int64_t u, int64_t v) const
    {
        const auto& p = pieceFor(own);
        const int64_t terms[7] = {y << 10, u << 10, v << 10, y * u, y * v, u * v, (y * u * v) >> 10};
        int64_t powers[7], sum = p.coefficients[0] << 20;
        std::copy(terms, terms + 7, powers);
        for (int order = 0; order < p.order; order++)
        {
            for (int i = 0; i < 7; i++)
            {
                sum += p.coefficients[1 + 7 * order + i] * powers[i];
                powers[i] = (powers[i] * terms[i]) >> 20;
            }
        }

        return std::clamp<int64_t>(sum >> 27, 0, 65535);
    }

    int correction(int value) const
    {
        const int64_t distance = value - offset;
        if (distance == 0)
        {
            return 0;
        }

        const int sign = distance < 0 ? -1 : 1;
        return std::clamp((2 * distance - sign) * slope + sign * 2 * threshold, -2 * limit, 2 * limit) >> 8;
    }
};

struct Mapping
{
    bool corrects;
    Curve curves[3];
};

// Reads the metadata one frame at a time, as parsing a whole film at once takes gigabytes.
class Metadata
{
public:
    explicit Metadata(const char* path)
    {
        std::ifstream file(path, std::ios::binary);
        _data.assign(std::istreambuf_iterator<char>(file), {});
        _position = findStart(0);
    }

    bool next(Mapping& mapping)
    {
        if (_position >= _data.size())
        {
            return false;
        }

        const size_t begin = _position + sizeof Start, end = findStart(begin);
        _position = end;

        auto* rpu = dovi_parse_unspec62_nalu(_data.data() + begin, end - begin);
        const auto* header = dovi_rpu_get_header(rpu);
        if (!header)
        {
            const char* error = dovi_rpu_get_error(rpu);
            fail(std::string("couldn't read the Dolby Vision metadata: ") + (error ? error : "unknown error"));
        }

        // A frame can leave the mapping out to say it's the same as before.
        if (const auto* source = dovi_rpu_get_data_mapping(rpu))
        {
            read(*header, *source);
            dovi_rpu_free_data_mapping(source);
            _any = true;
        }
        else if (!_any)
        {
            fail("the Dolby Vision metadata doesn't say how to combine the layers");
        }

        dovi_rpu_free_header(header);
        dovi_rpu_free(rpu);
        mapping = _current;
        return true;
    }

private:
    static constexpr uint8_t Start[4] = {0, 0, 0, 1};

    std::vector<uint8_t> _data;
    size_t _position = 0;
    Mapping _current{};
    bool _any = false;

    size_t findStart(size_t from) const
    {
        return std::search(_data.begin() + from, _data.end(), Start, Start + sizeof Start) - _data.begin();
    }

    void read(const DoviRpuDataHeader& header, const DoviRpuDataMapping& source)
    {
        if (header.coefficient_log2_denom != 23 || header.bl_bit_depth_minus8 != 2 || header.el_bit_depth_minus8 != 2)
        {
            fail("the Dolby Vision metadata is in an unsupported format");
        }

        _current = {};
        _current.corrects = !header.disable_residual_flag && source.nlq;
        for (int c = 0; c < 3; c++)
        {
            const auto& from = source.curves[c];
            auto& to = _current.curves[c];
            to.pieces = from.num_pivots_minus2 + 1;
            if (to.pieces > 8 || from.pivots.len != size_t(to.pieces) + 1)
            {
                fail("the Dolby Vision metadata is damaged");
            }

            // Each pivot is stored as the distance from the one before.
            for (int i = 0, sum = 0; i <= to.pieces; i++)
            {
                to.pivots[i] = sum += from.pivots.data[i];
            }

            to.usesAllChannels = from.mapping_idc == 1;
            for (int i = 0; i < to.pieces; i++)
            {
                auto& piece = to.piece[i];
                if (!to.usesAllChannels)
                {
                    const auto& p = *from.polynomial;
                    piece.order = p.poly_order_minus1.data[i] + 1;
                    for (int j = 0; j <= piece.order; j++)
                    {
                        piece.coefficients[j] = p.poly_coef_int.list[i]->data[j] * One + int64_t(p.poly_coef.list[i]->data[j]);
                    }

                    continue;
                }

                const auto& m = *from.mmr;
                piece.order = m.mmr_order_minus1.data[i] + 1;
                piece.coefficients[0] = m.mmr_constant_int.data[i] * One + int64_t(m.mmr_constant.data[i]);
                for (int order = 0; order < piece.order; order++)
                {
                    for (int j = 0; j < 7; j++)
                    {
                        piece.coefficients[1 + 7 * order + j] = m.mmr_coef_int.list[i]->list[order]->data[j] * One
                            + int64_t(m.mmr_coef.list[i]->list[order]->data[j]);
                    }
                }
            }

            if (_current.corrects)
            {
                const auto& n = *source.nlq;
                to.offset = n.nlq_offset[c];
                to.limit = n.vdr_in_max_int[c] * One + n.vdr_in_max[c];
                to.slope = n.linear_deadzone_slope_int[c] * One + n.linear_deadzone_slope[c];
                to.threshold = n.linear_deadzone_threshold_int[c] * One + n.linear_deadzone_threshold[c];
            }
        }
    }
};

class Y4mReader
{
public:
    std::string header;
    int width = 0, height = 0;

    explicit Y4mReader(const char* path) : _path(path), _file(fopen(path, "rb"))
    {
        char line[512];
        if (!_file || !fgets(line, sizeof line, _file))
        {
            fail("couldn't decode the video");
        }

        header = line;
        for (size_t space = header.find(' '); space != std::string::npos; space = header.find(' ', space + 1))
        {
            const char* value = header.c_str() + space + 2;
            switch (header[space + 1])
            {
                case 'W': width = atoi(value); break;
                case 'H': height = atoi(value); break;
                case 'C': _supported = strncmp(value, "420p10", 6) == 0; break;
            }
        }

        if (!_supported || width <= 0 || height <= 0 || width % 2 || height % 2)
        {
            fail("the video isn't 10-bit 4:2:0");
        }
    }

    bool read(Plane& frame)
    {
        char line[512];
        if (!fgets(line, sizeof line, _file))
        {
            return false;
        }

        frame.resize(size_t(width) * height * 3 / 2);
        if (strncmp(line, "FRAME", 5) != 0 || fread(frame.data(), 2, frame.size(), _file) != frame.size())
        {
            fail(std::string("a frame of video was cut short in ") + _path);
        }

        return true;
    }

private:
    const char* _path;
    FILE* _file;
    bool _supported = false;
};

struct Frame
{
    Mapping mapping;
    Plane base, enhancement, enlarged, baked;
    std::vector<int> rows;
};

// The filters for doubling the enhancement layer's size. Each new pair of samples sits either side of an old one for
// luma. For chroma, the first lands on the old one and the second halfway to the next.
struct Luma
{
    static int first(int a, int b, int c, int d, int) { return (-3 * a + 29 * b + 111 * c - 9 * d + 64) >> 7; }
    static int second(int, int b, int c, int d, int e) { return (-9 * b + 111 * c + 29 * d - 3 * e + 64) >> 7; }
};

struct Chroma
{
    static int first(int, int, int c, int, int) { return c; }
    static int second(int, int b, int c, int d, int e) { return (-307 * b + 2355 * c + 2355 * d - 307 * e + 2048) >> 12; }
};

template <class Filter>
static void enlarge(const uint16_t* from, int width, int height, uint16_t* to, std::vector<int>& rows)
{
    const int doubled = width * 2;
    rows.resize(size_t(doubled) * height);
    for (int y = 0; y < height; y++)
    {
        const uint16_t* in = from + size_t(y) * width;
        int* out = &rows[size_t(y) * doubled];
        auto edge = [&](int x) { return int(in[std::clamp(x, 0, width - 1)]); };
        for (int x = 0; x < width; x++)
        {
            if (x == 2 && width > 4)
            {
                for (; x < width - 2; x++)
                {
                    out[2 * x] = Filter::first(in[x - 2], in[x - 1], in[x], in[x + 1], in[x + 2]);
                    out[2 * x + 1] = Filter::second(in[x - 2], in[x - 1], in[x], in[x + 1], in[x + 2]);
                }
            }

            out[2 * x] = Filter::first(edge(x - 2), edge(x - 1), edge(x), edge(x + 1), edge(x + 2));
            out[2 * x + 1] = Filter::second(edge(x - 2), edge(x - 1), edge(x), edge(x + 1), edge(x + 2));
        }
    }

    for (int y = 0; y < height; y++)
    {
        auto row = [&](int i) { return &rows[size_t(std::clamp(i, 0, height - 1)) * doubled]; };
        const int *a = row(y - 2), *b = row(y - 1), *c = row(y), *d = row(y + 1), *e = row(y + 2);
        uint16_t* out = to + size_t(y) * 2 * doubled;
        for (int x = 0; x < doubled; x++)
        {
            out[x] = std::clamp(Filter::first(a[x], b[x], c[x], d[x], e[x]), 0, Codes - 1);
            out[x + doubled] = std::clamp(Filter::second(a[x], b[x], c[x], d[x], e[x]), 0, Codes - 1);
        }
    }
}

// The full picture is finer than 10-bit. Rounding by a different amount from pixel to pixel keeps smooth areas smooth.
static int toTenBit(int value, int x, int y)
{
    static constexpr int Dither[64] = {
        0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
        3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39, 13, 45, 5, 37, 63, 31, 55, 23, 61, 29, 53, 21};
    return std::clamp((value + Dither[(y & 7) * 8 + (x & 7)]) >> 6, 0, Codes - 1);
}

static void bake(Frame& f, int width, int height)
{
    const size_t luma = size_t(width) * height, chroma = luma / 4;
    f.enlarged.resize(f.base.size());
    f.baked.resize(f.base.size());
    enlarge<Luma>(f.enhancement.data(), width / 2, height / 2, f.enlarged.data(), f.rows);
    for (int c = 0; c < 2; c++)
    {
        enlarge<Chroma>(f.enhancement.data() + luma / 4 + c * chroma / 4, width / 4, height / 4,
            f.enlarged.data() + luma + c * chroma, f.rows);
    }

    const auto& curves = f.mapping.curves;
    int predicted[3][Codes], corrected[3][Codes];
    for (int c = 0; c < 3; c++)
    {
        for (int i = 0; i < Codes; i++)
        {
            predicted[c][i] = curves[c].usesAllChannels ? 0 : curves[c].predict(i);
            corrected[c][i] = f.mapping.corrects ? curves[c].correction(i) : 0;
        }
    }

    for (int y = 0; y < height; y++)
    {
        const size_t row = size_t(y) * width;
        for (int x = 0; x < width; x++)
        {
            f.baked[row + x] = toTenBit(
                predicted[0][f.base[row + x] & (Codes - 1)] + corrected[0][f.enlarged[row + x]], x, y);
        }
    }

    for (int c = 1; c < 3; c++)
    {
        for (int y = 0; y < height / 2; y++)
        {
            const uint16_t *top = &f.base[size_t(2 * y) * width], *bottom = top + width;
            const uint16_t *u = &f.base[luma + size_t(y) * width / 2], *v = u + chroma;
            const size_t row = luma + (c - 1) * chroma + size_t(y) * width / 2;
            for (int x = 0; x < width / 2; x++)
            {
                const int own = f.base[row + x] & (Codes - 1);
                int value = predicted[c][own];
                if (curves[c].usesAllChannels)
                {
                    // The brightness where this chroma sample sits.
                    const int left = std::max(2 * x - 1, 0), middle = 2 * x, right = 2 * x + 1;
                    const int brightness = (((top[left] + 2 * top[middle] + top[right] + 2) >> 2)
                        + ((bottom[left] + 2 * bottom[middle] + bottom[right] + 2) >> 2) + 1) >> 1;
                    value = curves[c].predict(own, curves[0].clampToRange(brightness),
                        curves[1].clampToRange(u[x]), curves[2].clampToRange(v[x]));
                }

                f.baked[row + x] = toTenBit(value + corrected[c][f.enlarged[row + x]], x, y);
            }
        }
    }
}

int main(int count, char** arguments)
{
    if (count != 4)
    {
        fail("expected a base layer, an enhancement layer and metadata");
    }

    Y4mReader base(arguments[1]), enhancement(arguments[2]);
    Metadata metadata(arguments[3]);
    if (enhancement.width * 2 != base.width || enhancement.height * 2 != base.height || base.width % 4 || base.height % 4)
    {
        fail("the enhancement layer isn't half the size of the base layer");
    }

    // Frames are worked on side by side and written in order.
    struct Job
    {
        std::unique_ptr<Frame> frame;
        std::future<void> done;
    };
    std::deque<Job> jobs;
    std::vector<std::unique_ptr<Frame>> spare;
    const size_t limit = std::clamp(std::thread::hardware_concurrency() / 3, 1u, 6u);

    auto writeOldest = [&]
    {
        auto job = std::move(jobs.front());
        jobs.pop_front();
        job.done.get();
        const auto& picture = job.frame->baked;
        if (fputs("FRAME\n", stdout) < 0 || fwrite(picture.data(), 2, picture.size(), stdout) != picture.size())
        {
            fail("couldn't pass the picture on to the encoder");
        }

        spare.push_back(std::move(job.frame));
    };

    fputs(base.header.c_str(), stdout);
    for (long frames = 0;; frames++)
    {
        if (spare.empty())
        {
            spare.push_back(std::make_unique<Frame>());
        }

        auto frame = std::move(spare.back());
        spare.pop_back();

        const bool hasBase = base.read(frame->base), hasEnhancement = enhancement.read(frame->enhancement),
            hasMetadata = metadata.next(frame->mapping);
        if (!hasBase || !hasEnhancement || !hasMetadata)
        {
            if (hasBase || hasEnhancement || hasMetadata)
            {
                fail(std::string("the ") + (!hasBase ? "base layer" : !hasEnhancement ? "enhancement layer" : "metadata")
                    + " ends after " + std::to_string(frames) + " frames, before the rest");
            }

            break;
        }

        auto* current = frame.get();
        jobs.push_back({std::move(frame), std::async(std::launch::async, [current, &base] { bake(*current, base.width, base.height); })});
        if (jobs.size() >= limit)
        {
            writeOldest();
        }
    }

    while (!jobs.empty())
    {
        writeOldest();
    }

    if (fflush(stdout) != 0)
    {
        fail("couldn't pass the picture on to the encoder");
    }
}
