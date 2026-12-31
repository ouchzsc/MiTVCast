// Local-only integration fixture. The production client rejects loopback.
// Use a private in-process copy of the internals so public initialization
// can remain strict and the fixture requires no real Windows host.
#include "../StreamControl.c"
#include <assert.h>

static void testXML(void) {
    Reply v;
#define PARSE(text) parseReply(&v, text, strlen(text))
    assert(!PARSE("<html/>"));
    assert(!PARSE("<!DOCTYPE root><root status_code='200'/>"));
    assert(!PARSE("<root status_code='200'><state>1</state><state>2</state></root>"));
    assert(PARSE("<root status_code='200'><App><AppTitle>Game</AppTitle><ID>4</ID></App>"
                 "<App><AppTitle>Desk&#116;op</AppTitle><ID>8</ID></App></root>") && v.desktopID == 8);
    assert(!PARSE("<root status_code='200'><App><ID>2</ID><AppTitle>Desktop</AppTitle></App>"
                  "<App><ID>3</ID><AppTitle>Desktop</AppTitle></App></root>"));
    assert(PARSE("<root status_code='401'/>") && v.status == 401);
    assert(!PARSE("<root status_code='200'><App><AppTitle>Desktop</AppTitle><ID>1&amp;2</ID></App></root>"));
    assert(PARSE("<root status_code='200'><App><AppTitle>Desktop Demo</AppTitle><ID>8</ID></App></root>") &&
           !v.desktopID);
    assert(decimal("2147483648") < 0 && decimal("+1") < 0 && decimal("0") == 0);
    assert(!isPrivateIPv4("127.0.0.1") && !isPrivateIPv4("10.1.2.3:123") && !isPrivateIPv4("10.1.2.3/test"));
    assert(isPrivateIPv4("172.20.0.5") && !isPrivateIPv4("172.32.0.5") && !isPrivateIPv4("255.255.255.255"));
}

int main(int argc, char *argv[]) {
    assert(argc == 2);
    testXML();
    assert(!mt_control_create("127.0.0.1", argv[1]));
    MTControl *c = mt_control_create("192.168.1.23", argv[1]);
    assert(c);
    strcpy(c->host, "127.0.0.1");
    SERVER_INFORMATION server;
    STREAM_CONFIGURATION conf;
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) < 0);
    assert(mt_control_prepare(c) == 1);
    assert(mt_control_pair(c, "ABCD") < 0);
    assert(mt_control_pair(c, "0123") < 0); // host rejected
    assert(faccessat(c->directory, TRUST_FILE, F_OK, 0) == -1);
    assert(mt_control_pair(c, "1234") < 0 && strstr(mt_control_error(c), "授权码不正确"));
    assert(faccessat(c->directory, TRUST_FILE, F_OK, 0) == -1);
    assert(mt_control_pair(c, "0123") == 0);
    assert(!saveTrust(c)); // never overwrite a trusted host
    mt_control_destroy(c);

    c = mt_control_create("10.0.0.55", argv[1]);
    assert(c);
    strcpy(c->host, "127.0.0.1");
    assert(mt_control_prepare(c) == 0);
    assert(mt_control_launch(c, &server, &conf, 0, 0, 0) < 0);
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) == 0);
    assert(conf.width == 1920 && conf.height == 1080 && conf.fps == 60 && conf.packetSize == 1392);
    assert(conf.encryptionFlags == (int)ENCFLG_ALL && conf.supportedVideoFormats == VIDEO_FORMAT_H264);
    assert(!strcmp(server.rtspSessionUrl, "rtspenc://127.0.0.1:48010"));
    assert(mt_control_launch(c, &server, &conf, 1280, 720, 30) == 0); // resume
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) < 0); // another app running
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) < 0); // unexpected session address
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) < 0); // plaintext session
    c->trust.pin[10] = c->trust.pin[10] == 'A' ? 'B' : 'A';
    assert(serverInfo(c, true) < 0 && strstr(mt_control_error(c), "证书"));
    mt_control_cancel(c);
    assert(mt_control_launch(c, &server, &conf, 1920, 1080, 60) < 0 && strstr(mt_control_error(c), "取消"));
    assert(fchmodat(c->directory, TRUST_FILE, 0644, 0) == 0 && readTrust(c) < 0);
    mt_control_destroy(c);
    puts("PASS · desktop trust, XML, PIN denial and approval, pinned mTLS, Desktop-only launch and resume, address checks");
}
