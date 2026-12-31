#include "DesktopKit.h"
#include "StreamControl/StreamControl.h"
#include <opus/opus_multistream.h>
#include <stdatomic.h>
#include <pthread.h>
#include <stdlib.h>
#include <stdio.h>
#include <string.h>

struct MTDesktop {
    MTControl *host;
    void *renderer;
    MTVideo video;
    MTAudio audio;
    OpusMSDecoder *decoder;
    int samples;
    int stage;
    int exitCode;
    bool ended, connected;
    atomic_bool cancelled, starting;
    atomic_int frames;
    char error[256];
};

// Moonlight supports one connection per process. Connect and close run on the
// same serial queue. Its termination callback runs on a separate detached thread.
static MTDesktop *current;
static pthread_mutex_t stateLock = PTHREAD_MUTEX_INITIALIZER;
static atomic_bool inputReady;

MTDesktop *mt_create(const char *address, const char *directory, void *renderer, MTVideo video, MTAudio audio) {
    if (!video || !audio) return NULL;
    MTDesktop *session = calloc(1, sizeof(*session));
    if (!session) return NULL;
    session->host = mt_control_create(address, directory);
    if (!session->host) { free(session); return NULL; }
    session->renderer = renderer;
    session->video = video;
    session->audio = audio;
    return session;
}

int mt_prepare(MTDesktop *session) { return mt_control_prepare(session->host); }
int mt_pair(MTDesktop *session, const char *pin) { return mt_control_pair(session->host, pin); }
const char *mt_error(MTDesktop *session) {
    return session->error[0] ? session->error : mt_control_error(session->host);
}

static void terminated(int code) {
    pthread_mutex_lock(&stateLock);
    if (current) {
        current->ended = true;
        current->exitCode = code;
        inputReady = false;
    }
    pthread_mutex_unlock(&stateLock);
}

bool mt_ended(MTDesktop *session, int *code) {
    pthread_mutex_lock(&stateLock);
    bool ended = session->ended;
    *code = session->exitCode;
    pthread_mutex_unlock(&stateLock);
    return ended;
}

static void failed(int stage, int error) { current->stage = stage; }

static int videoSetup(int format, int width, int height, int fps, void *context, int flags) {
    return format == VIDEO_FORMAT_H264 && width > 0 && height > 0 && width <= 4096 && height <= 2160 ? 0 : -1;
}

static int submit(PDECODE_UNIT unit) {
    int size = unit->fullLength;
    if (size <= 0 || size > 8388608) return DR_NEED_IDR;
    uint8_t *frame = malloc(size);
    if (!frame) return DR_NEED_IDR;
    int offset = 0;
    for (PLENTRY piece = unit->bufferList; piece; piece = piece->next) {
        if (piece->length <= 0 || piece->length > size - offset) { free(frame); return DR_NEED_IDR; }
        memcpy(frame + offset, piece->data, piece->length);
        offset += piece->length;
    }
    bool ok = offset == size && current->video(current->renderer, frame, size);
    free(frame);
    if (ok) atomic_fetch_add(&current->frames, 1);
    return ok ? DR_OK : DR_NEED_IDR;
}

static int audioSetup(int config, const POPUS_MULTISTREAM_CONFIGURATION opus, void *context, int flags) {
    if (opus->sampleRate != 48000 || opus->channelCount != 2 ||
        opus->samplesPerFrame <= 0 || opus->samplesPerFrame > 5760) return -1;
    current->samples = opus->samplesPerFrame;
    int error = 0;
    current->decoder = opus_multistream_decoder_create(48000, 2, opus->streams,
                                                       opus->coupledStreams, opus->mapping, &error);
    return current->decoder ? 0 : -1;
}

static void decode(char *data, int size) {
    int16_t pcm[5760 * 2];
    int n = opus_multistream_decode(current->decoder, (uint8_t *)data, size, pcm, current->samples, 0);
    if (n > 0) current->audio(current->renderer, (const uint8_t *)pcm, n * 4);
}

int mt_start(MTDesktop *session, int width, int height, int fps) {
    if (session->cancelled || current) return -1;
    SERVER_INFORMATION server;
    STREAM_CONFIGURATION config;
    if (mt_control_launch(session->host, &server, &config, width, height, fps) != 0 || session->cancelled) return -1;
    CONNECTION_LISTENER_CALLBACKS listener;
    DECODER_RENDERER_CALLBACKS video;
    AUDIO_RENDERER_CALLBACKS audio;
    LiInitializeConnectionCallbacks(&listener);
    LiInitializeVideoCallbacks(&video);
    LiInitializeAudioCallbacks(&audio);
    listener.connectionTerminated = terminated;
    listener.stageFailed = failed;
    video.setup = videoSetup;
    video.submitDecodeUnit = submit;
    audio.init = audioSetup;
    audio.decodeAndPlaySample = decode;
    pthread_mutex_lock(&stateLock);
    current = session;
    pthread_mutex_unlock(&stateLock);
    session->starting = true;
    if (session->cancelled) { session->starting = false; return -1; }
    int status = LiStartConnection(&server, &config, &listener, &video, &audio, NULL, 0, NULL, 0);
    session->starting = false;
    if (status) {
        snprintf(session->error, sizeof(session->error), "串流启动失败（%s，%d）。请检查 Windows 防火墙与显卡编码设置。",
                 session->stage ? LiGetStageName(session->stage) : "Moonlight", status);
        return -1;
    }
    session->connected = true;
    pthread_mutex_lock(&stateLock);
    inputReady = !session->ended && !session->cancelled;
    pthread_mutex_unlock(&stateLock);
    return 0;
}

void mt_interrupt(MTDesktop *session) {
    session->cancelled = true;
    inputReady = false;
    mt_control_cancel(session->host);
    if (session->starting) LiInterruptConnection();
}

void mt_close(MTDesktop *session) {
    inputReady = false;
    if (session->connected) LiStopConnection();
    pthread_mutex_lock(&stateLock);
    if (current == session) current = NULL;
    pthread_mutex_unlock(&stateLock);
    if (session->decoder) opus_multistream_decoder_destroy(session->decoder);
    mt_control_destroy(session->host);
    free(session);
}

int mt_frame_count(MTDesktop *session) { return session->frames; }
int mt_rtt(void) {
    uint32_t ms, variance;
    return inputReady && LiGetEstimatedRttInfo(&ms, &variance) ? (int)ms : -1;
}
void mt_mouse_move(int16_t x, int16_t y, int16_t width, int16_t height) {
    if (inputReady) LiSendMousePositionEvent(x, y, width, height);
}
void mt_mouse_button(int button, bool down) {
    if (inputReady) LiSendMouseButtonEvent(down ? BUTTON_ACTION_PRESS : BUTTON_ACTION_RELEASE, button);
}
void mt_mouse_scroll(int16_t vertical, int16_t horizontal) {
    if (!inputReady) return;
    if (vertical) LiSendHighResScrollEvent(vertical);
    if (horizontal) LiSendHighResHScrollEvent(horizontal);
}
void mt_key(uint8_t key, bool down, uint8_t modifiers) {
    if (inputReady) LiSendKeyboardEvent(0x8000 | key, down ? KEY_ACTION_DOWN : KEY_ACTION_UP, modifiers);
}
