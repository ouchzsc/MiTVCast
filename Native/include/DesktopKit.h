#pragma once
#include <stdbool.h>
#include <stdint.h>

typedef struct MTDesktop MTDesktop;
typedef bool (*MTVideo)(void *, const uint8_t *, int);
typedef void (*MTAudio)(void *, const uint8_t *, int);

MTDesktop *mt_create(const char *address, const char *directory, void *renderer, MTVideo video, MTAudio audio);
int mt_prepare(MTDesktop *);
int mt_pair(MTDesktop *, const char *pin);
int mt_start(MTDesktop *, int width, int height, int fps);
const char *mt_error(MTDesktop *);
void mt_interrupt(MTDesktop *);
void mt_close(MTDesktop *);
bool mt_ended(MTDesktop *, int *code);
int mt_frame_count(MTDesktop *);
int mt_rtt(void);

void mt_mouse_move(int16_t x, int16_t y, int16_t width, int16_t height);
void mt_mouse_button(int button, bool down);
void mt_mouse_scroll(int16_t vertical, int16_t horizontal);
void mt_key(uint8_t key, bool down, uint8_t modifiers);
