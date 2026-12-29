import java.io.*;
import java.nio.file.*;
import java.util.*;
import org.jetbrains.kotlin.cli.js.K2JSCompiler;
import org.jetbrains.kotlin.cli.common.ExitCode;

class Compiler {
    public static void main(String[] args) throws Exception {
        ProcessHandle.current().parent().ifPresent(parent ->
            parent.onExit().thenRun(() -> Runtime.getRuntime().halt(1)));
        var input = new BufferedReader(new InputStreamReader(System.in));
        for (String path; (path = input.readLine()) != null;) {
            try {
                var options = Files.readAllLines(Path.of(path)).toArray(String[]::new);
                var status = new K2JSCompiler().exec(System.err, options);
                System.out.println("result=" + status.getCode());
            } catch (Throwable error) {
                error.printStackTrace();
                System.out.println("result=1");
            }
        }
    }
}
