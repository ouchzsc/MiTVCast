#include "PinnedCatalog.h"
#include <arpa/inet.h>
#include <curl/curl.h>
#include <pthread.h>
#include <stdio.h>
#include <string.h>

static pthread_once_t once = PTHREAD_ONCE_INIT;
static CURLcode initialized = CURLE_FAILED_INIT;
static void initialize(void) { initialized = curl_global_init(CURL_GLOBAL_DEFAULT); }

struct Transfer {
    uint32_t ipv4;
    unsigned char *data;
    size_t limit, used;
    int (*cancelled)(void);
    int exceeded;
};

// Enforce the pin before connect, even if libcurl did not match its resolve entry.
static curl_socket_t open_socket(void *context, curlsocktype purpose, struct curl_sockaddr *address) {
    struct Transfer *t = context;
    if (purpose != CURLSOCKTYPE_IPCXN || address->family != AF_INET ||
        address->addrlen != sizeof(struct sockaddr_in)) return CURL_SOCKET_BAD;
    const struct sockaddr_in *peer = (const struct sockaddr_in *)&address->addr;
    if (peer->sin_addr.s_addr != t->ipv4 || peer->sin_port != htons(443)) return CURL_SOCKET_BAD;
    return socket(address->family, address->socktype, address->protocol);
}

static size_t receive(char *bytes, size_t size, size_t count, void *context) {
    struct Transfer *t = context;
    if (!size || count > (t->limit - t->used) / size) { t->exceeded = 1; return 0; }
    memcpy(t->data + t->used, bytes, size * count);
    t->used += size * count;
    return size * count;
}

static int progress(void *context, curl_off_t a, curl_off_t b, curl_off_t c, curl_off_t d) {
    return ((struct Transfer *)context)->cancelled();
}

int mitv_fetch_catalog(const char *url, const char *host, uint32_t ipv4,
                       void *data, size_t limit, int (*cancelled)(void)) {
    if (pthread_once(&once, initialize) || initialized != CURLE_OK) return 0;
    char ip[INET_ADDRSTRLEN], entry[280];
    if (!inet_ntop(AF_INET, &ipv4, ip, sizeof(ip)) || strlen(host) > 253) return 0;
    snprintf(entry, sizeof(entry), "%s:443:%s", host, ip);
    struct curl_slist *resolve = curl_slist_append(NULL, entry);
    if (!resolve) return 0;
    struct Transfer t = {ipv4, data, limit, 0, cancelled, 0};
    int result = 0;
    long status = 0;
    CURL *curl = curl_easy_init();
    if (!curl) goto done;
#define SET(option, value) if (curl_easy_setopt(curl, CURLOPT_##option, value) != CURLE_OK) goto done
    SET(URL, url);
    SET(PROTOCOLS_STR, "https");
    SET(RESOLVE, resolve);
    SET(OPENSOCKETFUNCTION, open_socket);
    SET(OPENSOCKETDATA, &t);
    SET(PROXY, "");
    SET(FOLLOWLOCATION, 0L);
    SET(SSL_VERIFYPEER, 1L);
    SET(SSL_VERIFYHOST, 2L);
    SET(SSLVERSION, (long)CURL_SSLVERSION_TLSv1_2);
    SET(NOSIGNAL, 1L);
    SET(CONNECTTIMEOUT, 12L);
    SET(TIMEOUT, 25L);
    SET(USERAGENT, "MiTVCast");
    SET(MAXFILESIZE, (long)limit);
    SET(WRITEFUNCTION, receive);
    SET(WRITEDATA, &t);
    SET(NOPROGRESS, 0L);
    SET(XFERINFOFUNCTION, progress);
    SET(XFERINFODATA, &t);
#undef SET
    CURLcode code = curl_easy_perform(curl);
    if (t.exceeded || code == CURLE_FILESIZE_EXCEEDED) result = -1;
    else if (code == CURLE_OK && curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &status) == CURLE_OK &&
             status == 200) result = (int)t.used;
done:
    if (curl) curl_easy_cleanup(curl);
    curl_slist_free_all(resolve);
    return result;
}
