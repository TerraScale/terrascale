#include <Python.h>
#include "frozen.h"

#define HOST(name) __attribute__((import_module("terrascale"),import_name(#name)))
HOST(input_len) int input_len(void);
HOST(input_read) void input_read(char *);
HOST(response_read) void response_read(char *);
HOST(output_write) void output_write(const char *, int);
HOST(error_write) void error_write(const char *, int);
#define SERVICE(name) HOST(name) int name(const char *, int);
#include "services.h"
#undef SERVICE

char bundle[8388608];
static PyObject *dispatch;

static PyObject *invoke(PyObject *self, PyObject *args) {
    const char *service, *frame;
    Py_ssize_t size;
    if (!PyArg_ParseTuple(args, "sy#", &service, &frame, &size)) return NULL;
    int length = -1;
#define SERVICE(name) if (!strcmp(service, #name)) length = name(frame, size);
#include "services.h"
#undef SERVICE
    if (length < 0) return PyErr_Format(PyExc_ValueError, "Unknown host module");
    PyObject *answer = PyBytes_FromStringAndSize(NULL, length);
    if (answer) response_read(PyBytes_AS_STRING(answer));
    return answer;
}

static PyMethodDef methods[] = {{"invoke", invoke, METH_VARARGS, NULL}, {NULL}};
static struct PyModuleDef bridge = {PyModuleDef_HEAD_INIT, "_bridge", NULL, -1, methods};
static PyObject *create(void) { return PyModule_Create(&bridge); }

static int failure(const char *message) {
    error_write(message, strlen(message));
    return 1;
}

static int run(const char *name) {
    if (!dispatch) {
        PyImport_FrozenModules = frozen;
        PyImport_AppendInittab("_bridge", create);
        PyConfig config;
        PyConfig_InitIsolatedConfig(&config);
        config.site_import = 0;
        config.write_bytecode = 0;
        config.module_search_paths_set = 1;
        config.buffered_stdio = 0;
        config.install_signal_handlers = 0;
        PyConfig_SetString(&config, &config.home, L"/");
        PyStatus status = Py_InitializeFromConfig(&config);
        PyConfig_Clear(&config);
        if (PyStatus_Exception(status)) return failure(status.err_msg ? status.err_msg : "Python initialization failed");
        PyObject *scope = PyModule_GetDict(PyImport_AddModule("__main__"));
        PyObject *init = PyRun_String(bundle, Py_file_input, scope, scope);
        if (!init) {
            PyErr_Print();
            return failure("Python bootstrap failed");
        }
        Py_DECREF(init);
        dispatch = PyDict_GetItemString(scope, "_dispatch");
        if (!dispatch) return failure("Missing Python dispatcher");
        Py_INCREF(dispatch);
    }
    PyObject *input = PyBytes_FromStringAndSize(NULL, input_len());
    if (!input) return failure("Input exceeds memory budget");
    input_read(PyBytes_AS_STRING(input));
    PyObject *answer = PyObject_CallFunction(dispatch, "sO", name, input);
    Py_DECREF(input);
    if (!answer) {
        PyErr_Print();
        return failure("Python dispatcher failed");
    }
    int failed = PyUnicode_Check(answer);
    Py_ssize_t size;
    if (failed) {
        const char *message = PyUnicode_AsUTF8AndSize(answer, &size);
        error_write(message, size);
    } else {
        output_write(PyBytes_AS_STRING(answer), PyBytes_GET_SIZE(answer));
    }
    Py_DECREF(answer);
    return failed;
}
#define HANDLER(name) __attribute__((export_name(#name))) int guest_##name(void) { return run(#name); }
#include "handlers.h"
