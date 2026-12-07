package main

import (
	"bytes"
	"encoding/binary"
	"os"
	"path/filepath"
	"testing"
)

func TestFetchOne(t *testing.T) {
	dir := t.TempDir()
	data := make([]byte, 100000)
	for i := range data {
		data[i] = byte(i * 7)
	}
	path := filepath.Join(dir, "a b.jpg")
	os.WriteFile(path, data, 0600)
	frame := fetchOne("42 0:32768,98304:32768,200000:10 " + path)
	if binary.BigEndian.Uint32(frame[0:]) != 42 || binary.BigEndian.Uint32(frame[4:]) != 1 || binary.BigEndian.Uint32(frame[8:]) != 3 {
		t.Fatalf("bad head %v", frame[:12])
	}
	o := 12
	want := [][2]int{{0, 32768}, {98304, 100000 - 98304}, {200000, 0}}
	for _, w := range want {
		off := int(binary.BigEndian.Uint64(frame[o:]))
		n := int(binary.BigEndian.Uint32(frame[o+8:]))
		if off != w[0] || n != w[1] {
			t.Fatalf("part at %d len %d, want %v", off, n, w)
		}
		if n > 0 && !bytes.Equal(frame[o+12:o+12+n], data[off:off+n]) {
			t.Fatalf("part at %d: wrong bytes", off)
		}
		o += 12 + n
	}
	if o != len(frame) {
		t.Fatalf("frame length %d, parts end at %d", len(frame), o)
	}
	missing := fetchOne("7 0:10 " + filepath.Join(dir, "none"))
	if binary.BigEndian.Uint32(missing[4:]) != 0 || len(missing) != 12 {
		t.Fatalf("missing file: %v", missing)
	}
}
