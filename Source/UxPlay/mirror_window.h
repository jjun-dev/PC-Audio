#ifndef PC_AUDIO_MIRROR_WINDOW_H
#define PC_AUDIO_MIRROR_WINDOW_H

#include <stdint.h>
#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    int volume;
    int pinned;
    bool closed;
} mirror_changes_t;

uintptr_t mirror_window_start(const char *title, int volume, bool pinned, bool japanese);
void mirror_window_show(int width, int height);
void mirror_window_hide(void);
void mirror_window_set_volume(int level);
mirror_changes_t mirror_window_take_changes(void);
void mirror_window_stop(void);

#ifdef __cplusplus
}
#endif

#endif
