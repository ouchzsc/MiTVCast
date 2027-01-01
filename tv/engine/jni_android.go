package main

/*
#cgo LDFLAGS: -llog
#include <android/log.h>
#include <stdlib.h>
#include <jni.h>
static inline void diagnosticLine(const char *line) {
    __android_log_write(ANDROID_LOG_INFO, "MiTVCastBT", line);
}
static inline jint sizeOfArray(JNIEnv *env, jbyteArray data) {
    return (*env)->GetArrayLength(env,data);
}
static inline void copyIn(JNIEnv *env,jbyteArray data,jint n, void *dst) {
    (*env)->GetByteArrayRegion(env,data,0,n,dst);
}
static inline void copyOut(JNIEnv *env,jbyteArray data,jint offset,jint n,void *src) {
    (*env)->SetByteArrayRegion(env,data,offset,n,src);
}
static inline jbyteArray bytes(JNIEnv *env, jint n,void *src) {
    jbyteArray data=(*env)->NewByteArray(env,n);
    if(data) copyOut(env,data,0,n,src);
    return data;
}
static inline jlongArray metrics(JNIEnv *env, jint n, void *src) {
    jlongArray data=(*env)->NewLongArray(env,n);
    if(data) (*env)->SetLongArrayRegion(env,data,0,n,src);
    return data;
}
*/
import "C"

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"
)

// JNI receives opaque integers only. Reads may be in flight when the TV
// exits playback. The cancelled context wakes them before close tears down.
var sessions sync.Map
var sequence atomic.Int64

func init() {
	diagnosticSink = func(line string) {
		msg := C.CString(line)
		C.diagnosticLine(msg)
		C.free(unsafe.Pointer(msg))
	}
}

func input(env *C.JNIEnv, data C.jbyteArray) []byte {
	n := C.sizeOfArray(env, data)
	if n <= 0 || n > 4<<20 {
		return nil
	}
	buf := make([]byte, n)
	C.copyIn(env, data, n, unsafe.Pointer(&buf[0]))
	return buf
}

//export Java_local_mitvcast_tv_NativeTorrent_inspect
func Java_local_mitvcast_tv_NativeTorrent_inspect(env *C.JNIEnv, obj C.jobject, data C.jbyteArray) C.jbyteArray {
	m, err := inspect(input(env, data))
	if err != nil {
		return 0
	}
	buf, err := json.Marshal(m.videos)
	if err != nil {
		return 0
	}
	return C.bytes(env, C.jint(len(buf)), unsafe.Pointer(&buf[0]))
}

//export Java_local_mitvcast_tv_NativeTorrent_start
func Java_local_mitvcast_tv_NativeTorrent_start(env *C.JNIEnv, obj C.jobject, data C.jbyteArray, index C.jint, root C.jbyteArray, limit C.jlong) (result C.jlong) {
	defer func() {
		if recover() != nil {
			result = 0
		}
	}()
	m, err := inspect(input(env, data))
	if err != nil {
		return 0
	}
	if int64(limit) < 4*m.info.PieceLength {
		return -1
	}
	s, err := start(m, int(index), string(input(env, root)), int64(limit), clientConfig(m))
	if err != nil {
		return 0
	}
	key := sequence.Add(1)
	sessions.Store(key, s)
	return C.jlong(key)
}

//export Java_local_mitvcast_tv_NativeTorrent_read
func Java_local_mitvcast_tv_NativeTorrent_read(env *C.JNIEnv, obj C.jobject, id C.jlong, pos C.jlong, data C.jbyteArray, off C.jint, count C.jint) C.jint {
	v, ok := sessions.Load(int64(id))
	if !ok || off < 0 || count <= 0 || off > C.sizeOfArray(env, data)-count {
		return -3
	}
	buf := make([]byte, min(int(count), 128<<10))
	n, err := v.(*session).read(int64(pos), buf, 400*time.Millisecond)
	if n > 0 {
		C.copyOut(env, data, off, C.jint(n), unsafe.Pointer(&buf[0]))
		return C.jint(n)
	}
	if errors.Is(err, context.DeadlineExceeded) {
		return -2
	}
	if errors.Is(err, io.EOF) {
		return -1
	}
	return -3
}

//export Java_local_mitvcast_tv_NativeTorrent_stats
func Java_local_mitvcast_tv_NativeTorrent_stats(env *C.JNIEnv, obj C.jobject, id C.jlong) C.jlongArray {
	v, ok := sessions.Load(int64(id))
	if !ok {
		return 0
	}
	arr := v.(*session).stats()
	return C.metrics(env, C.jint(len(arr)), unsafe.Pointer(&arr[0]))
}

//export Java_local_mitvcast_tv_NativeTorrent_close
func Java_local_mitvcast_tv_NativeTorrent_close(env *C.JNIEnv, obj C.jobject, id C.jlong) {
	if v, ok := sessions.LoadAndDelete(int64(id)); ok {
		v.(*session).close()
	}
}
