#!/usr/bin/env python3
"""森域长物清单/镜像静态服务（阿里云 8707）。

与 `python3 -m http.server` 同目录同端口，但支持 HTTP Range（206）与多线程，
供 PCL 下载引擎分段并发、断点续传拉取 files/ 下的整合包镜像文件；不限速。
用法：neol_pack_server.py [端口] [目录]
"""
import os
import re
import sys
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer


class RangeHandler(SimpleHTTPRequestHandler):
    server_version = "NeoLPack/1.0"
    protocol_version = "HTTP/1.1"

    def send_head(self):
        path = self.translate_path(self.path)
        if os.path.isdir(path):
            return super().send_head()
        try:
            f = open(path, "rb")
        except OSError:
            self.send_error(404, "File not found")
            return None
        size = os.fstat(f.fileno()).st_size
        range_header = self.headers.get("Range", "")
        match = re.fullmatch(r"bytes=(\d*)-(\d*)", range_header.strip())
        if match and (match.group(1) or match.group(2)):
            if match.group(1):
                start = int(match.group(1))
                end = int(match.group(2)) if match.group(2) else size - 1
            else:  # 后缀范围 bytes=-N
                start = max(0, size - int(match.group(2)))
                end = size - 1
            if start > end or start >= size:
                f.close()
                self.send_response(416)
                self.send_header("Content-Range", f"bytes */{size}")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return None
            end = min(end, size - 1)
            length = end - start + 1
            self.send_response(206)
            self.send_header("Content-Type", self.guess_type(path))
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.send_header("Content-Length", str(length))
            self.end_headers()
            f.seek(start)
            self._range_remaining = length
            return f
        self.send_response(200)
        self.send_header("Content-Type", self.guess_type(path))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(size))
        self.end_headers()
        self._range_remaining = size
        return f

    def copyfile(self, source, outputfile):
        remaining = getattr(self, "_range_remaining", None)
        if remaining is None:
            return super().copyfile(source, outputfile)
        while remaining > 0:
            chunk = source.read(min(256 * 1024, remaining))
            if not chunk:
                break
            outputfile.write(chunk)
            remaining -= len(chunk)

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


def main():
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8707
    directory = sys.argv[2] if len(sys.argv) > 2 else "/home/admin/neol-pack"
    handler = partial(RangeHandler, directory=directory)
    with ThreadingHTTPServer(("0.0.0.0", port), handler) as httpd:
        print(f"NeoL pack server on 0.0.0.0:{port} dir={directory}", flush=True)
        httpd.serve_forever()


if __name__ == "__main__":
    main()
