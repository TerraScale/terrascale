import sys
from importlib.machinery import ModuleSpec

_sources = globals()["_sources"]


class _Modules:
    def find_spec(self, fullname, path=None, target=None):
        if fullname in _sources:
            filename, _ = _sources[fullname]
            return ModuleSpec(
                fullname,
                self,
                origin=filename,
                is_package=filename.endswith("/__init__.py"),
            )

    def create_module(self, spec):
        return None

    def exec_module(self, module):
        filename, source = _sources[module.__name__]
        module.__file__ = filename
        exec(compile(source, filename, "exec"), module.__dict__)


sys.meta_path.insert(0, _Modules())
_app = None


class _Log:
    encoding = "utf-8"

    def __init__(self, level):
        self.level = level
        self.buffered = ""

    def write(self, message):
        self.buffered += message
        while "\n" in self.buffered:
            line, self.buffered = self.buffered.split("\n", 1)
            self.emit(line)
        if len(self.buffered) >= 4096:
            self.flush()
        return len(message)

    def emit(self, message):
        from terrascale_guest import log

        if message:
            log.write(level=self.level, message=message)

    def flush(self):
        message, self.buffered = self.buffered, ""
        self.emit(message)

    def isatty(self):
        return False


sys.stdout = _Log("info")
sys.stderr = _Log("error")


def _dispatch(name, frame):
    global _app
    try:
        if _app is None:
            from app import app

            _app = app
        return _app.dispatch(name, frame)
    except BaseException as exc:
        trace = []
        tb = exc.__traceback__
        while tb:
            code = tb.tb_frame.f_code
            trace.append(f"    at {code.co_name} ({code.co_filename}:{tb.tb_lineno}:1)")
            tb = tb.tb_next
        return type(exc).__name__ + "\n" + "\n".join(reversed(trace))
    finally:
        sys.stdout.flush()
        sys.stderr.flush()
