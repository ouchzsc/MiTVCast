#pragma once
#include <Limelight.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct MTControl MTControl;

// Allocate per attempt. Directory is private to the selected MiTVCast peer ID.
// All operations except cancel are serialized on the streaming worker.
MTControl *mt_control_create(const char *ipv4, const char *directory);
int mt_control_prepare(MTControl *control); // 0 ready, 1 needs host PIN approval, -1 error
int mt_control_pair(MTControl *control, const char *pin); // blocking, up to 120s for PIN
int mt_control_launch(MTControl *control, SERVER_INFORMATION *server, STREAM_CONFIGURATION *config,
                      int width, int height, int fps);
const char *mt_control_error(const MTControl *control);
void mt_control_cancel(MTControl *control);
// Call after the worker and LiStopConnection have returned. The server strings
// returned by launch belong to this instance and expire with it.
void mt_control_destroy(MTControl *control);

#ifdef __cplusplus
}
#endif
