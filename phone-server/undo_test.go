package main

// Run on a phone or emulator (the package needs Linux): tests/run-emulators.ps1 builds
// these with "go test -c" and runs them over adb.

import (
	"bytes"
	"math/rand"
	"os"
	"path/filepath"
	"testing"
)

func TestGaps(t *testing.T) {
	var c coverage
	c.add(10, 20)
	c.add(30, 40)
	got := c.gaps(0, 50)
	want := [][2]int64{{0, 10}, {20, 30}, {40, 50}}
	if len(got) != len(want) {
		t.Fatalf("gaps %v, want %v", got, want)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("gaps %v, want %v", got, want)
		}
	}
	if g := c.gaps(12, 18); len(g) != 0 {
		t.Fatalf("inside a range: %v", g)
	}
	if g := c.gaps(15, 35); len(g) != 1 || g[0] != [2]int64{20, 30} {
		t.Fatalf("across: %v", g)
	}
}

// Random overwrites, growth and cuts, then restore: the file is exactly as before.
func TestUndoRestores(t *testing.T) {
	dir := t.TempDir()
	rnd := rand.New(rand.NewSource(1))
	for round := 0; round < 20; round++ {
		orig := make([]byte, 1+rnd.Intn(3<<20))
		rnd.Read(orig)
		path := filepath.Join(dir, "f.bin")
		os.WriteFile(path, orig, 0600)
		f, _ := os.OpenFile(path, os.O_RDWR, 0)
		u, err := newUndo(int64(len(orig)))
		if err != nil {
			t.Fatal(err)
		}
		for i := 0; i < 30; i++ {
			st, _ := f.Stat()
			if rnd.Intn(6) == 0 {
				n := rnd.Int63n(st.Size() + 1)
				if err := u.save(f, n, st.Size()); err != nil {
					t.Fatal(err)
				}
				f.Truncate(n)
				continue
			}
			b := make([]byte, 1+rnd.Intn(300000))
			rnd.Read(b)
			off := rnd.Int63n(st.Size() + 100000)
			if err := u.save(f, off, off+int64(len(b))); err != nil {
				t.Fatal(err)
			}
			f.WriteAt(b, off)
		}
		var killed bool = round%2 == 1
		if killed {
			// as after a server killed outright: the next start applies the log by its path
			f.Close()
			u.f.Close()
			if err := restoreFile(u.path, path); err != nil {
				t.Fatal(err)
			}
			os.Remove(u.path)
		} else {
			if err := u.restore(f); err != nil {
				t.Fatal(err)
			}
			u.drop()
			f.Close()
		}
		now, _ := os.ReadFile(path)
		if !bytes.Equal(now, orig) {
			t.Fatalf("round %d (killed %v): restored file differs (len %d vs %d)", round, killed, len(now), len(orig))
		}
		if _, err := os.Stat(u.path); !os.IsNotExist(err) {
			t.Fatalf("undo log left behind")
		}
	}
}
