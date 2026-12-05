#include <setjmp.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "pc.h"

#ifdef _WIN32
#include <windows.h>
#define API __declspec(dllexport)
#else
#define API __attribute__((visibility("default")))
#endif

#define WIDTH 1024
#define HEIGHT 768
#define FRAME_BYTES (WIDTH * HEIGHT * 4)

struct tracked {
    void *pointer;
    int file;
    struct tracked *next;
};

static struct tracked *resources;
static PC *pc;
static uint8_t *pixels;
static jmp_buf failure;
static int protected_call;
static unsigned revision;
static unsigned reported;

_Noreturn void pcvm_fail(void)
{
    if (protected_call)
        longjmp(failure, 1);
    abort();
}

static void record(void *pointer, int file)
{
    struct tracked *entry = malloc(sizeof(*entry));
    if (!entry) {
        if (file) fclose(pointer);
        else free(pointer);
        pcvm_fail();
    }
    *entry = (struct tracked){ pointer, file, resources };
    resources = entry;
}

static void forget(void *pointer)
{
    struct tracked **current = &resources;
    while (*current && (*current)->pointer != pointer)
        current = &(*current)->next;
    if (!*current)
        return;
    struct tracked *entry = *current;
    *current = entry->next;
    free(entry);
}

void *pcvm_malloc(size_t size)
{
    void *result = malloc(size ? size : 1);
    if (!result) pcvm_fail();
    record(result, 0);
    return result;
}

void *pcvm_calloc(size_t count, size_t size)
{
    if (count && size > SIZE_MAX / count) pcvm_fail();
    size_t length = count * size;
    void *result = pcvm_malloc(length);
    memset(result, 0, length);
    return result;
}

void *pcvm_realloc(void *pointer, size_t size)
{
    if (!pointer) return pcvm_malloc(size);
    struct tracked *entry = resources;
    while (entry && entry->pointer != pointer) entry = entry->next;
    if (!entry) pcvm_fail();
    void *result = realloc(pointer, size ? size : 1);
    if (!result) pcvm_fail();
    entry->pointer = result;
    return result;
}

void pcvm_free(void *pointer)
{
    forget(pointer);
    free(pointer);
}

char *pcvm_strdup(const char *text)
{
    size_t length = strlen(text) + 1;
    char *copy = pcvm_malloc(length);
    memcpy(copy, text, length);
    return copy;
}

FILE *pcvm_fopen(const char *path, const char *mode)
{
    FILE *file = fopen(path, mode);
    if (file) record(file, 1);
    return file;
}

int pcvm_fclose(FILE *file)
{
    forget(file);
    return fclose(file);
}

API void pcvm_close(void)
{
    while (resources) {
        struct tracked *entry = resources;
        resources = entry->next;
        if (entry->file) fclose(entry->pointer);
        else free(entry->pointer);
        free(entry);
    }
    pc = NULL;
    pixels = NULL;
}

uint32_t get_uticks(void)
{
#ifdef _WIN32
    return (uint32_t)(GetTickCount64() * UINT64_C(1000));
#else
    struct timespec tick;
    if (clock_gettime(CLOCK_MONOTONIC, &tick) != 0) return 0;
    return (uint32_t)tick.tv_sec * 1000000u + (uint32_t)tick.tv_nsec / 1000u;
#endif
}

void *bigmalloc(size_t size)
{
    return pcvm_malloc(size);
}

/* Tiny386 requests its BIOS ending at 1 MiB and the video ROM starting at 0xC0000. */
int load_rom(void *memory, const char *file, uword address, int backward)
{
    FILE *input = pcvm_fopen(file, "rb");
    if (!input || fseek(input, 0, SEEK_END) != 0) pcvm_fail();
    long size = ftell(input);
    long limit = backward ? 256 * 1024 : 128 * 1024;
    if (size <= 0 || size > limit || fseek(input, 0, SEEK_SET) != 0)
        pcvm_fail();

    size_t start = backward ? address - (size_t)size : address;
    if (fread((uint8_t *)memory + start, 1, (size_t)size, input) != (size_t)size)
        pcvm_fail();
    pcvm_fclose(input);
    return (int)size;
}

static void changed(void *context, int x, int y, int width, int height)
{
    (void)context; (void)x; (void)y; (void)width; (void)height;
    revision++;
}

API int pcvm_open(const char *bios, const char *video, const char *disk, const char *iso)
{
    if (pc != NULL || !bios || !video || ((!disk || !*disk) && (!iso || !*iso)))
        return 0;
    if (setjmp(failure)) {
        protected_call = 0;
        pcvm_close();
        return 0;
    }
    protected_call = 1;
    PCConfig config = {0};
    config.bios = pcvm_strdup(bios);
    config.vga_bios = pcvm_strdup(video);
    config.disks[0] = disk && *disk ? pcvm_strdup(disk) : NULL;
    config.disks[2] = iso && *iso ? pcvm_strdup(iso) : NULL;
    config.iscd[2] = 1;
    config.mem_size = 128 * 1024 * 1024;
    config.vga_mem_size = 8 * 1024 * 1024;
    config.cpu_gen = 5;
    config.fpu = 1;
    config.width = WIDTH;
    config.height = HEIGHT;
    pixels = pcvm_calloc(FRAME_BYTES, 1);
    pc = pc_new(changed, NULL, pixels, &config);
    load_bios_and_reset(pc);
    pc->boot_start_time = get_uticks();
    revision = 1;
    reported = 0;
    protected_call = 0;
    return 1;
}

API int pcvm_step(void)
{
    if (!pc || pc->shutdown_state == 8) return 0;
    if (setjmp(failure)) {
        protected_call = 0;
        pcvm_close();
        return -1;
    }

    protected_call = 1;
    pc_step(pc);
    pc_vga_step(pc);
    protected_call = 0;
    return 1;
}

API int pcvm_frame(uint8_t *target, int length)
{
    if (!pc || !target || length != FRAME_BYTES || revision == reported) return 0;
    reported = revision;
    for (size_t y = 0; y < HEIGHT; y++) {
        const uint8_t *source = pixels + y * WIDTH * 4u;
        uint8_t *out = target + (HEIGHT - 1u - y) * WIDTH * 4u;
        for (size_t x = 0; x < WIDTH; x++, source += 4, out += 4) {
            out[0] = source[2];
            out[1] = source[1];
            out[2] = source[0];
            out[3] = 255;
        }
    }
    return 1;
}

API void pcvm_key(int pressed, int scan_code)
{
    if (pc && ((scan_code >= 1 && scan_code <= 0x7f) ||
        (scan_code >= 0xe000 && scan_code <= 0xe07f)))
        ps2_put_keycode(pc->kbd, pressed != 0, scan_code);
}

API void pcvm_mouse(int dx, int dy, int buttons)
{
    if (pc)
        ps2_mouse_event(pc->mouse, dx, dy, 0, buttons & 7);
}
