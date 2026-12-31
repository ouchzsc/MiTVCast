// SPDX-License-Identifier: GPL-3.0-or-later
// MiTVCast's client for the default Sunshine Desktop profile. Pairing and
// certificate generation are implemented by moonlight-common-c. Wire fields
// follow Moonlight Embedded libgamestream/client.c (Iwan Timmer et al.,
// GPL-3.0-or-later) and Sunshine src/nvhttp.cpp.
#include "StreamControl.h"

#include <arpa/inet.h>
#include <curl/curl.h>
#include <errno.h>
#include <expat.h>
#include <fcntl.h>
#include <limits.h>
#include <openssl/crypto.h>
#include <openssl/evp.h>
#include <openssl/rand.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>
#include <uuid/uuid.h>

#define MAX_REPLY (1024 * 1024)
#define TRUST_FILE "desktop.pair"
#define HTTPS_PORT 47984
#define HTTP_PORT 47989

// Private, fixed-size, zero-padded file format. Never deserialize pointers.
typedef struct {
    char magic[8], client[17], pin[53], certificate[8192], key[8192];
} Trust;

struct MTControl {
    char host[INET_ADDRSTRLEN];
    int directory;
    Trust trust;
    const char *error;
    bool prepared, paired;
    atomic_bool cancelled;
    char version[64], gfe[64], rtsp[128];
    int codecMask, activeApp;
};

typedef struct {
    char *body;
    size_t size;
} Response;

static int fail(MTControl *c, const char *message) {
    if (c) c->error = message;
    return -1;
}

const char *mt_control_error(const MTControl *c) {
    if (!c) return "无法创建桌面连接，请检查设备地址和本机存储权限。";
    if (atomic_load(&c->cancelled)) return "已取消连接。";
    return c->error ? c->error : "";
}

static bool isPrivateIPv4(const char *address) {
    struct in_addr ip;
    char text[INET_ADDRSTRLEN];
    if (!address || inet_pton(AF_INET, address, &ip) != 1 ||
        !inet_ntop(AF_INET, &ip, text, sizeof(text)) || strcmp(address, text)) return false;
    uint32_t n = ntohl(ip.s_addr);
    return (n >> 24) == 10 || (n >> 20) == 0xac1 || (n >> 16) == 0xc0a8;
}

static pthread_once_t curlOnce = PTHREAD_ONCE_INIT;
static CURLcode curlStatus = CURLE_FAILED_INIT;
static void initCurl(void) { curlStatus = curl_global_init(CURL_GLOBAL_DEFAULT); }

MTControl *mt_control_create(const char *ipv4, const char *directory) {
    if (!isPrivateIPv4(ipv4) || !directory || *directory != '/') return NULL;
    pthread_once(&curlOnce, initCurl);
    if (curlStatus != CURLE_OK) return NULL;
    if (mkdir(directory, 0700) != 0 && errno != EEXIST) return NULL;
    int fd = open(directory, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) return NULL;
    struct stat st;
    if (fstat(fd, &st) || st.st_uid != geteuid() || (st.st_mode & 077)) {
        close(fd);
        return NULL;
    }
    MTControl *c = calloc(1, sizeof(*c));
    if (!c) { close(fd); return NULL; }
    c->directory = fd;
    strcpy(c->host, ipv4);
    atomic_init(&c->cancelled, false);
    return c;
}

void mt_control_cancel(MTControl *c) {
    if (c) atomic_store(&c->cancelled, true);
}

void mt_control_destroy(MTControl *c) {
    if (!c) return;
    close(c->directory);
    OPENSSL_cleanse(c, sizeof(*c));
    free(c);
}

static void hex(const void *bytes, size_t length, char *out) {
    const unsigned char *p = bytes;
    for (size_t i = 0; i < length; i++) snprintf(out + 2*i, 3, "%02x", p[i]);
}

static bool generateTrust(Trust *t) {
    unsigned char id[8];
    if (RAND_bytes(id, sizeof(id)) != 1) return false;
    const CLIENT_KEYPAIR_CONFIG options = {.commonName = "MiTVCast", .parameter = "2048", .algorithm = "RSA"};
    PCLIENT_KEYPAIR pair = LiGenerateClientKeyPair(&options);
    if (!pair) return false;
    bool ok = pair->clientCertPem && pair->clientKeyPem &&
              strlen(pair->clientCertPem) < sizeof(t->certificate) && strlen(pair->clientKeyPem) < sizeof(t->key);
    if (ok) {
        strcpy(t->magic, "MTC1");
        hex(id, sizeof(id), t->client);
        strcpy(t->certificate, pair->clientCertPem);
        strcpy(t->key, pair->clientKeyPem);
    }
    LiFreeClientKeyPair(pair);
    return ok;
}

// A damaged or inaccessible pin must never silently become a fresh enrollment.
static int readTrust(MTControl *c) {
    int fd = openat(c->directory, TRUST_FILE, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (fd < 0) return errno == ENOENT ? 1 : -1;
    Trust *t = &c->trust;
    struct stat st;
    bool valid = !fstat(fd, &st) && S_ISREG(st.st_mode) && st.st_nlink == 1 && st.st_uid == geteuid() &&
                 !(st.st_mode & 077) && st.st_size == sizeof(*t) && read(fd, t, sizeof(*t)) == sizeof(*t);
    close(fd);
    if (!valid || memcmp(t->magic, "MTC1", 5) || t->client[16] || strspn(t->client, "0123456789abcdef") != 16 ||
        t->pin[52] || strncmp(t->pin, "sha256//", 8) || strlen(t->pin) != 52 ||
        strspn(t->pin + 8, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/") != 43 ||
        t->pin[51] != '=' || !t->certificate[0] || !t->key[0] || t->certificate[sizeof(t->certificate)-1] ||
        t->key[sizeof(t->key)-1]) return -1;
    return 0;
}

static bool saveTrust(MTControl *c) {
    // A cancelled or raced enrollment must not replace a different trusted host.
    char tmp[48];
    snprintf(tmp, sizeof(tmp), ".desktop-%s.tmp", c->trust.client);
    int fd = openat(c->directory, tmp, O_CREAT | O_WRONLY | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
    if (fd < 0) return false;
    bool ok = write(fd, &c->trust, sizeof(c->trust)) == sizeof(c->trust) && !fsync(fd);
    if (close(fd)) ok = false;
    if (ok) ok = !renameatx_np(c->directory, tmp, c->directory, TRUST_FILE, RENAME_EXCL);
    if (!ok) unlinkat(c->directory, tmp, 0);
    return ok;
}

// Convert Moonlight's SHA-256 SPKI identity to libcurl's pinned-key encoding.
// This profile supports Sunshine's own self-signed certificate only.
static bool serverPin(MTControl *c, const char *pem) {
    PSERVER_IDENTITY identity = NULL;
    int status = LiComputeServerIdentityFromCert(pem, c->host, HTTPS_PORT, &identity);
    if (status < 0) return false;
    bool ok = false;
    if (status == LI_SID_OK && !strncmp(identity->serverId, "spki-", 5)) {
        long size = 0;
        unsigned char *digest = OPENSSL_hexstr2buf(identity->serverId + 5, &size);
        if (digest && size == 32) {
            memcpy(c->trust.pin, "sha256//", 8);
            ok = EVP_EncodeBlock((unsigned char *)c->trust.pin + 8, digest, 32) == 44;
        }
        OPENSSL_free(digest);
    }
    LiFreeServerIdentity(identity);
    return ok;
}

static size_t appendResponse(char *data, size_t size, size_t count, void *opaque) {
    Response *out = opaque;
    if (!size || count > (MAX_REPLY - out->size) / size) return 0;
    size_t n = size * count;
    char *next = realloc(out->body, out->size + n + 1);
    if (!next) return 0;
    out->body = next;
    memcpy(next + out->size, data, n);
    out->size += n;
    next[out->size] = 0;
    return n;
}

static int checkCancelled(void *ctx, curl_off_t a, curl_off_t b, curl_off_t d, curl_off_t e) {
    (void)a; (void)b; (void)d; (void)e;
    return atomic_load(&((MTControl *)ctx)->cancelled);
}

// No proxy, redirects or user-provided URL. HTTPS is always mutually authenticated.
// The server's verified SPKI replaces Web PKI since Sunshine generates a local
// certificate. Do not make any request when libcurl rejects a security option.
static bool request(MTControl *c, const HTTP_REQUEST_DATA *r, Response *out) {
    bool cleanup = !strcmp(r->path, "/unpair");
    if (atomic_load(&c->cancelled) && !cleanup) return false;
    CURL *curl = curl_easy_init();
    if (!curl) return false;
    struct curl_slist *headers = NULL;
    char *url = NULL;
    bool ok = false;
    if (asprintf(&url, "%s://%s:%d%s?%s", r->useHttps ? "https" : "http", c->host,
                 r->useHttps ? HTTPS_PORT : HTTP_PORT, r->path, r->query ? r->query : "") < 0)
        goto done;
#define SET(name, value) do { if (curl_easy_setopt(curl, CURLOPT_##name, value) != CURLE_OK) goto done; } while (0)
    SET(URL, url);
    SET(PROXY, "");
    SET(FOLLOWLOCATION, 0L);
    SET(NOSIGNAL, 1L);
    SET(CONNECTTIMEOUT_MS, 4000L);
    SET(TIMEOUT_MS, cleanup ? 1500L : (r->timeoutMs ? (long)r->timeoutMs : 120000L));
    SET(WRITEFUNCTION, appendResponse);
    SET(WRITEDATA, out);
    if (!cleanup) {
        SET(NOPROGRESS, 0L);
        SET(XFERINFOFUNCTION, checkCancelled);
        SET(XFERINFODATA, c);
    }
    if (r->useHttps) {
        if (!c->trust.pin[0]) goto done;
        struct curl_blob cert = {c->trust.certificate, strlen(c->trust.certificate), CURL_BLOB_COPY};
        struct curl_blob key = {c->trust.key, strlen(c->trust.key), CURL_BLOB_COPY};
        SET(PINNEDPUBLICKEY, c->trust.pin);
        SET(SSLCERT_BLOB, &cert);
        SET(SSLKEY_BLOB, &key);
        SET(SSL_VERIFYHOST, 0L);
        SET(SSL_VERIFYPEER, 0L);
    }
    if (r->postBody) {
        SET(POSTFIELDSIZE_LARGE, (curl_off_t)r->postBodyLength);
        SET(POSTFIELDS, r->postBody);
        if (r->contentType) {
            char header[128];
            if (snprintf(header, sizeof(header), "Content-Type: %s", r->contentType) >= (int)sizeof(header)) goto done;
            headers = curl_slist_append(NULL, header);
            if (!headers) goto done;
            SET(HTTPHEADER, headers);
        }
    }
#undef SET
    CURLcode result = curl_easy_perform(curl);
    long status = 0;
    ok = result == CURLE_OK && curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &status) == CURLE_OK &&
         status == 200 && out->size > 0;
    if (result == CURLE_SSL_PINNEDPUBKEYNOTMATCH)
        fail(c, "Windows 的桌面证书已改变，连接已停止。请先核对设备，再重新授权。");
    else if (result == CURLE_OPERATION_TIMEDOUT && !r->timeoutMs)
        fail(c, "桌面授权超时，请重新申请并在 Windows 上确认。");
done:
    curl_easy_cleanup(curl);
    curl_slist_free_all(headers);
    free(url);
    return ok;
}

enum Field { VERSION, GFE, STATE, CURRENT, PAIR_STATUS, CODECS, PORT, GAME, RESUME, RTSP, TITLE, APP_ID, FIELD_COUNT };
static const char *const tags[FIELD_COUNT] = {
    "appversion", "GfeVersion", "state", "currentgame", "PairStatus", "ServerCodecModeSupport",
    "HttpsPort", "gamesession", "resume", "sessionUrl0", "AppTitle", "ID"
};

typedef struct {
    char value[FIELD_COUNT][128];
    unsigned seen;
    int status, desktopID;
    XML_Parser parser;
    int depth, field;
    bool app;
} Reply;

static int decimal(const char *text) {
    if (!*text || strspn(text, "0123456789") != strlen(text)) return -1;
    errno = 0;
    long n = strtol(text, NULL, 10);
    return !errno && n <= INT_MAX ? (int)n : -1;
}

static void XMLCALL rejectDTD(void *arg, const char *name, const char *a, const char *b, int present) {
    (void)name; (void)a; (void)b; (void)present;
    XML_StopParser(((Reply *)arg)->parser, XML_FALSE);
}

static void XMLCALL beginElement(void *arg, const char *name, const char **attrs) {
    Reply *v = arg;
    if (++v->depth > 16 || v->field >= 0) { XML_StopParser(v->parser, XML_FALSE); return; }
    if (v->depth == 1) {
        if (strcmp(name, "root")) { XML_StopParser(v->parser, XML_FALSE); return; }
        for (; *attrs; attrs += 2) if (!strcmp(attrs[0], "status_code")) v->status = decimal(attrs[1]);
    } else if (v->depth == 2 && !strcmp(name, "App")) {
        v->app = true;
        v->seen &= ~((1u << TITLE) | (1u << APP_ID));
        v->value[TITLE][0] = v->value[APP_ID][0] = 0;
    } else if (v->depth == (v->app ? 3 : 2)) {
        for (int i = v->app ? TITLE : 0; i < (v->app ? FIELD_COUNT : TITLE); i++) {
            if (strcmp(tags[i], name)) continue;
            if (v->seen & (1u << i)) { XML_StopParser(v->parser, XML_FALSE); return; }
            v->seen |= (1u << i);
            v->field = i;
            break;
        }
    }
}

static void XMLCALL fieldText(void *arg, const char *text, int length) {
    Reply *v = arg;
    if (v->field < 0 || length <= 0) return;
    char *field = v->value[v->field];
    size_t used = strlen(field);
    if (used + length >= sizeof(v->value[0])) { XML_StopParser(v->parser, XML_FALSE); return; }
    memcpy(field + used, text, length);
    field[used + length] = 0;
}

static void XMLCALL endElement(void *arg, const char *name) {
    (void)name;
    Reply *v = arg;
    if (v->depth == 2 && v->app) {
        v->app = false;
        if (!strcmp(v->value[TITLE], "Desktop")) {
            int id = decimal(v->value[APP_ID]);
            if (id < 1 || v->desktopID) { XML_StopParser(v->parser, XML_FALSE); return; }
            v->desktopID = id;
        }
    }
    v->field = -1;
    v->depth--;
}

static bool parseReply(Reply *v, const char *body, size_t size) {
    memset(v, 0, sizeof(*v));
    v->field = -1;
    if (!size || size > MAX_REPLY || !(v->parser = XML_ParserCreate(NULL))) return false;
    XML_SetUserData(v->parser, v);
    XML_SetStartDoctypeDeclHandler(v->parser, rejectDTD);
    XML_SetElementHandler(v->parser, beginElement, endElement);
    XML_SetCharacterDataHandler(v->parser, fieldText);
    bool ok = XML_Parse(v->parser, body, (int)size, XML_TRUE) == XML_STATUS_OK && v->status != 0;
    XML_ParserFree(v->parser);
    v->parser = NULL;
    return ok;
}

static int query(MTControl *c, bool secure, const char *path, const char *args, Reply *reply) {
    uuid_t uuid;
    uuid_string_t id;
    uuid_generate_random(uuid);
    uuid_unparse_lower(uuid, id);
    char params[1024];
    int n = snprintf(params, sizeof(params), "uniqueid=%s&uuid=%s%s", c->trust.client, id, args);
    if (n < 0 || n >= (int)sizeof(params)) return fail(c, "桌面请求超长。");
    HTTP_REQUEST_DATA r = {.path = path, .query = params, .useHttps = secure, .timeoutMs = *args ? 25000 : 6000};
    Response out = {0};
    bool sent = request(c, &r, &out);
    OPENSSL_cleanse(params, sizeof(params));
    bool parsed = sent && parseReply(reply, out.body, out.size);
    free(out.body);
    if (!sent) return c->error ? -1 : fail(c, "无法连接 Sunshine，请确认 Windows 已启用桌面共享，并允许专用网络访问。");
    if (!parsed) return fail(c, "Sunshine 返回了无效数据。");
    if (reply->status == 401 || reply->status == 403)
        return fail(c, "桌面授权无效或已撤销，请忘记此设备的桌面授权并重新配对。");
    if (reply->status == 503) return fail(c, "请检查 Windows 的显示器和显卡编码器是否可用。");
    return reply->status == 200 ? 0 : fail(c, "Sunshine 未接受桌面请求，请检查 Windows 端状态。");
}

static int serverInfo(MTControl *c, bool secure) {
    Reply reply;
    if (query(c, secure, "/serverinfo", "", &reply)) return -1;
    const char *version = reply.value[VERSION], *gfe = reply.value[GFE];
    int active = decimal(reply.value[CURRENT]), codecs = decimal(reply.value[CODECS]);
    int major, minor, patch, variant, length = 0;
    if (strlen(version) >= sizeof(c->version) || strlen(gfe) >= sizeof(c->gfe) ||
        sscanf(version, "%5d.%5d.%5d.%5d%n", &major, &minor, &patch, &variant, &length) != 4 ||
        length != (int)strlen(version) || major != 7 || minor < 0 || patch < 0 || variant >= 0 ||
        (strcmp(reply.value[STATE], "SUNSHINE_SERVER_FREE") && strcmp(reply.value[STATE], "SUNSHINE_SERVER_BUSY")) ||
        decimal(reply.value[PORT]) != HTTPS_PORT || active < 0 || codecs < 0 || !(codecs & SCM_H264))
        return fail(c, "需要使用默认端口、支持 H.264 的 Sunshine 桌面服务。");
    if (secure && strcmp(reply.value[PAIR_STATUS], "1"))
        return fail(c, "Windows 没有授权这台 Mac，请重新配对。");
    strcpy(c->version, version);
    strcpy(c->gfe, gfe);
    c->activeApp = active;
    c->codecMask = codecs;
    return 0;
}

int mt_control_prepare(MTControl *c) {
    if (!c || c->prepared || atomic_load(&c->cancelled)) return fail(c, "请重新开始连接。");
    int state = readTrust(c);
    if (state < 0) return fail(c, "本机桌面授权记录损坏或权限异常，请检查后重新配对。");
    if (state == 1) {
        if (serverInfo(c, false)) return -1;
        if (!generateTrust(&c->trust)) return fail(c, "无法创建本机桌面证书。");
    } else {
        if (serverInfo(c, true)) return -1;
        c->paired = true;
    }
    c->prepared = true;
    return state;
}

int mt_control_pair(MTControl *c, const char *pin) {
    if (!c || !c->prepared || c->paired || atomic_load(&c->cancelled) ||
        !pin || strlen(pin) != 4 || strspn(pin, "0123456789") != 4)
        return fail(c, "需要有效的四位授权码。");
    c->error = NULL;
    PAIRING_CONFIG options = {
        .pin = pin, .clientCertPem = c->trust.certificate, .clientKeyPem = c->trust.key,
        .uniqueId = c->trust.client, .clientDeviceName = "MiTVCast", .appVersion = c->version
    };
    PPAIRING_CONTEXT pairing = LiAllocatePairingContext(&options);
    if (!pairing) return fail(c, "无法发起桌面授权。");
    Response previous = {0};
    int status;
    bool pinned = false;
    for (;;) {
        PHTTP_REQUEST_DATA r = NULL;
        status = LiNextPairingStep(pairing, &r, (uint8_t *)previous.body, previous.size);
        free(previous.body);
        previous = (Response){0};
        if (status != LI_PS_SEND_REQ || !r) break;
        bool valid = true;
        if (r->useHttps) {
            valid = r->unverifiedCertPem && serverPin(c, r->unverifiedCertPem);
            pinned = valid;
        }
        if (!valid || !request(c, r, &previous)) {
            free(previous.body);
            previous = (Response){0}; // Moonlight emits /unpair on transport failure.
        }
        LiFreeHttpRequestData(r);
    }
    LiFreePairingContext(pairing);
    if (status != LI_PS_OK || !pinned || atomic_load(&c->cancelled)) {
        if (c->error) return -1;
        if (status == LI_PS_INCORRECT_PIN) return fail(c, "授权码不正确，请重试。");
        if (status == LI_PS_ALREADY_IN_PROGRESS) return fail(c, "Windows 正在处理其他配对，请稍后重试。");
        return fail(c, "桌面配对未完成，请在 Windows 的 Sunshine 中确认本机授权码。");
    }
    if (!saveTrust(c)) return fail(c, "本机无法保存桌面授权，请检查目录权限并重新连接。");
    c->paired = true;
    return 0;
}

int mt_control_launch(MTControl *c, SERVER_INFORMATION *server, STREAM_CONFIGURATION *config,
                      int width, int height, int fps) {
    if (!c || !c->paired || !server || !config || atomic_load(&c->cancelled))
        return fail(c, "请先完成桌面授权。");
    if (width < 640 || width > 3840 || height < 360 || height > 2160 ||
        (width & 1) || (height & 1) || fps < 24 || fps > 120)
        return fail(c, "不支持该桌面画质。");
    c->error = NULL;
    if (serverInfo(c, true)) return -1;
    Reply list;
    if (query(c, true, "/applist", "", &list)) return -1;
    if (!list.desktopID) return fail(c, "Sunshine 中没有 Desktop 桌面，请在 Windows 恢复默认桌面项目。");
    if (c->activeApp && c->activeApp != list.desktopID)
        return fail(c, "Windows 正在串流其他程序，请先结束该会话。");

    LiInitializeStreamConfiguration(config);
    config->width = width;
    config->height = height;
    config->fps = fps;
    config->bitrate = width * height * fps / 6200;
    if (config->bitrate < 5000) config->bitrate = 5000;
    if (config->bitrate > 80000) config->bitrate = 80000;
    config->packetSize = 1392;
    config->streamingRemotely = STREAM_CFG_LOCAL;
    config->audioConfiguration = AUDIO_CONFIGURATION_STEREO;
    config->supportedVideoFormats = VIDEO_FORMAT_H264;
    config->colorSpace = COLORSPACE_REC_709;
    config->encryptionFlags = ENCFLG_ALL;
    uint32_t iv;
    if (RAND_bytes((unsigned char *)config->remoteInputAesKey, sizeof(config->remoteInputAesKey)) != 1 ||
        RAND_bytes((unsigned char *)&iv, sizeof(iv)) != 1)
        return fail(c, "无法建立安全桌面会话。");
    memcpy(config->remoteInputAesIv, &iv, sizeof(iv));
    char key[33], args[512];
    hex(config->remoteInputAesKey, sizeof(config->remoteInputAesKey), key);
    int n = snprintf(args, sizeof(args),
        "&appid=%d&mode=%dx%dx%d&additionalStates=1&sops=0&rikey=%s&rikeyid=%d"
        "&localAudioPlayMode=0&surroundAudioInfo=%d&remoteControllersBitmap=0&gcmap=0%s",
        list.desktopID, width, height, fps, key, (int32_t)ntohl(iv),
        SURROUNDAUDIOINFO_FROM_AUDIO_CONFIGURATION(config->audioConfiguration), LiGetLaunchUrlQueryParameters());
    OPENSSL_cleanse(key, sizeof(key));
    Reply reply;
    int result = n < 0 || n >= (int)sizeof(args) ? fail(c, "桌面参数无效。") :
                 query(c, true, c->activeApp ? "/resume" : "/launch", args, &reply);
    OPENSSL_cleanse(args, sizeof(args));
    if (result) return result;
    if (strcmp(reply.value[c->activeApp ? RESUME : GAME], "1"))
        return fail(c, "Windows 未启动桌面会话。");
    snprintf(c->rtsp, sizeof(c->rtsp), "rtspenc://%s:48010", c->host);
    if (strcmp(reply.value[RTSP], c->rtsp))
        return fail(c, "桌面地址或加密方式异常，连接已停止。");
    LiInitializeServerInformation(server);
    server->address = c->host;
    server->serverInfoAppVersion = c->version;
    server->serverInfoGfeVersion = c->gfe[0] ? c->gfe : NULL;
    server->serverCodecModeSupport = c->codecMask;
    server->rtspSessionUrl = c->rtsp;
    return 0;
}
