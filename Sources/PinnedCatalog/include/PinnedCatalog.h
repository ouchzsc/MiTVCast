#pragma once
#include <stdint.h>
#include <stddef.h>

// IPv4 is in network byte order. Returns byte count, 0 on failure or -1 for an oversized response.
int mitv_fetch_catalog(const char *url, const char *host, uint32_t ipv4,
                       void *data, size_t limit, int (*cancelled)(void));
