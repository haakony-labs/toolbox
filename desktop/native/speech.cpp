// Per-session Whisper worker. stdin carries little-endian float32 mono 16 kHz
// phrases, prefixed by a uint32 sample count. stdout is line-oriented.
#include "whisper.h"
#include "ggml-backend.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <string>
#include <vector>
#ifdef TOOLBOX_OPENVINO
#include <openvino/openvino.hpp>
#endif

static std::string expected;
static bool initialized = false, failed = false, coreml = false;
static void log_message(enum ggml_log_level, const char *msg, void *) {
    if (!expected.empty() && strstr(msg, expected.c_str())) initialized = true;
    if (strstr(msg, "failed to initialize") && strstr(msg, "backend")) failed = true;
    if (strstr(msg, "Core ML model loaded")) coreml = true;
}

static std::string clean(std::string value) {
    for (auto &ch : value) if (ch == '\t' || ch == '\n' || ch == '\r') ch = ' ';
    return value;
}

// Whisper uses an ordinal within the GPU subset. Re-resolve it at launch,
// since device order can change between discovery and transcription.
static int gpu_device(const std::string &selected) {
    int ordinal = 0;
    for (size_t i = 0; i < ggml_backend_dev_count(); ++i) {
        struct ggml_backend_dev_props p{};
        ggml_backend_dev_get_props(ggml_backend_dev_get(i), &p);
        if (p.type != GGML_BACKEND_DEVICE_TYPE_GPU && p.type != GGML_BACKEND_DEVICE_TYPE_IGPU) continue;
        const std::string desc = clean(p.description);
        const std::string id = p.device_id && *p.device_id ? clean(p.device_id) : desc;
        if (selected.empty()) {
            printf("%s\t%s\t%s\t%zu\n", p.type == GGML_BACKEND_DEVICE_TYPE_GPU ? "gpu" : "integrated",
                   id.c_str(), desc.c_str(), p.memory_total);
        } else if (selected == id) {
            expected = std::string("using ") + p.name + " backend";
            return ordinal;
        }
        ++ordinal;
    }
    return -1;
}

#ifdef TOOLBOX_APPLE
// Core ML builds look next to a model filename for an encoder. A file
// stream keeps a Metal-only selection independent of any installed encoder.
static whisper_context *metal_model(const char *file, whisper_context_params params) {
    auto f = fopen(file, "rb");
    if (!f) return nullptr;
    whisper_model_loader loader{
        f, [](void *ctx, void *buf, size_t n) { return fread(buf, 1, n, static_cast<FILE *>(ctx)); },
        [](void *ctx) { return feof(static_cast<FILE *>(ctx)) != 0; },
        [](void *ctx) { fclose(static_cast<FILE *>(ctx)); }
    };
    return whisper_init_with_params(&loader, params);
}
#endif

int main(int argc, char **argv) try {
    whisper_log_set(log_message, nullptr);
    if (argc == 2 && !strcmp(argv[1], "--list")) {
#ifdef TOOLBOX_OPENVINO
        ov::Core engine;
        for (const auto &dev : engine.get_available_devices()) {
            if (dev == "NPU" || dev.rfind("NPU.", 0) == 0)
                printf("npu\t%s\t%s\t0\n", dev.c_str(), clean(engine.get_property(dev, ov::device::full_name)).c_str());
        }
#else
        gpu_device("");
#endif
        return 0;
    }
    if (argc < 5) return 2;
    auto params = whisper_context_default_params();
    params.use_gpu = false;
#ifndef TOOLBOX_OPENVINO
    if (strcmp(argv[4], "coreml")) {
        params.gpu_device = gpu_device(argv[4]);
        if (params.gpu_device < 0) return 3;
        params.use_gpu = true;
    }
#endif
    std::unique_ptr<whisper_context, decltype(&whisper_free)> ctx(
#ifdef TOOLBOX_APPLE
        params.use_gpu ? metal_model(argv[1], params) :
#endif
        whisper_init_from_file_with_params(argv[1], params), whisper_free);
    if (!ctx || failed || (params.use_gpu && (!initialized || coreml))) return 4;
#ifdef TOOLBOX_APPLE
    if (!params.use_gpu && !coreml) return 5;
#elif defined(TOOLBOX_OPENVINO)
    if (argc != 7 || whisper_ctx_init_openvino_encoder(ctx.get(), argv[5], argv[4], argv[6]) != 0) return 5;
#endif
    auto options = whisper_full_default_params(WHISPER_SAMPLING_BEAM_SEARCH);
    options.n_threads = std::max(1, atoi(argv[3]));
    options.language = argv[2];
    options.no_context = options.no_timestamps = true;
    options.print_realtime = options.print_progress = options.print_timestamps = options.print_special = false;
    puts("READY");
    fflush(stdout);
    // A count of 0xFFFFFFFF starts a prompt frame: uint32 byte length, then UTF-8 glossary text.
    std::string prompt;
    uint32_t n;
    while (fread(&n, sizeof(n), 1, stdin) == 1) {
        if (n == 0xFFFFFFFFu) {
            uint32_t bytes;
            if (fread(&bytes, sizeof(bytes), 1, stdin) != 1 || bytes > 4096) return 6;
            prompt.assign(bytes, '\0');
            if (bytes && fread(prompt.data(), 1, bytes, stdin) != bytes) return 6;
            options.initial_prompt = prompt.empty() ? nullptr : prompt.c_str();
            continue;
        }
        if (!n || n > 30 * 16000) return 6;
        std::vector<float> samples(n);
        if (fread(samples.data(), sizeof(float), n, stdin) != n) return 6;
        if (whisper_full(ctx.get(), options, samples.data(), n)) return 7;
        std::string text;
        for (int i = 0; i < whisper_full_n_segments(ctx.get()); ++i)
            text += whisper_full_get_segment_text(ctx.get(), i);
        printf("TEXT\t%s\n", clean(text).c_str());
        fflush(stdout);
    }
    return 0;
} catch (const std::exception &e) {
    fprintf(stderr, "%s\n", e.what());
    return 8;
}
