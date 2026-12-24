#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdlib.h>
#include <unistd.h>

static void wait_when_slow(void)
{
    const char *file = getenv("SLOW_SYNC_FILE");
    if (file != NULL && access(file, F_OK) == 0)
        usleep((useconds_t)atoi(getenv("SLOW_SYNC_MS")) * 1000);
}

int fsync(int descriptor)
{
    int (*next)(int) = (int (*)(int))dlsym(RTLD_NEXT, "fsync");
    wait_when_slow();
    return next(descriptor);
}

int fdatasync(int descriptor)
{
    int (*next)(int) = (int (*)(int))dlsym(RTLD_NEXT, "fdatasync");
    wait_when_slow();
    return next(descriptor);
}
