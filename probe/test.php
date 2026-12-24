<?php
// Temporary host test. Takes no input and runs one fixed, harmless command.
header('Content-Type: text/plain; charset=utf-8');
header('Cache-Control: no-store');
echo "php: yes, " . PHP_MAJOR_VERSION . "." . PHP_MINOR_VERSION . "\n";
echo "64-bit: " . (PHP_INT_SIZE === 8 ? "yes" : "no") . "\n";
echo "time limit: " . ini_get('max_execution_time') . " s\n";
$can = function_exists('proc_open');
echo "proc_open available: " . ($can ? "yes" : "no") . "\n";
if ($can) {
    $p = @proc_open('cmd /c echo hello', [1 => ['pipe', 'w'], 2 => ['pipe', 'w']], $pipes);
    $out = is_resource($p) ? trim(stream_get_contents($pipes[1])) : '';
    if (is_resource($p)) { proc_close($p); }
    echo "start a program: " . ($out === 'hello' ? "yes" : "no") . "\n";
}
$f = @tempnam(sys_get_temp_dir(), 'ltx');
echo "write temporary files: " . ($f && @file_put_contents($f, 'x') === 1 ? "yes" : "no") . "\n";
if ($f) { @unlink($f); }
