package main

import (
	"bufio"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
	"unsafe"

	"golang.org/x/sys/unix"
)

// watch reports changes in folders, so the PC can show new photos at once instead of
// waiting for its listing to expire.
//
// Stdin: "+FOLDER" to watch a folder, "-FOLDER" to stop (paths relative to root, as the PC
// sees them). Stdout: a folder's path each time something in it changed (several changes
// within a moment give one line).
//
// Two sources, because neither sees everything on Android: inotify reports changes made
// through the shared-storage file system (most apps, the adb shell); the folder's own time
// stamp, looked at every second, also catches files the media provider writes underneath
// it (the camera, screenshots).
func watch(root string, in io.Reader, out io.Writer) {
	fd, err := unix.InotifyInit1(unix.IN_CLOEXEC)
	if err != nil {
		fd = -1 // time stamps only
	}
	var mu sync.Mutex
	wds := map[int32]string{}    // watch descriptor -> folder
	byDir := map[string]int32{}  // folder -> watch descriptor
	stamps := map[string]int64{} // folder -> last seen change time (ns)
	changed := map[string]bool{}

	abs := func(rel string) string {
		if rel == "" || rel == "." {
			return root
		}
		if strings.HasPrefix(rel, "/") {
			return rel
		}
		return filepath.Join(root, rel)
	}
	stamp := func(dir string) int64 {
		var st unix.Stat_t
		if unix.Stat(abs(dir), &st) != nil {
			return -1
		}
		return st.Mtim.Nano() ^ st.Ctim.Nano()
	}

	// Commands from the PC.
	go func() {
		sc := bufio.NewScanner(in)
		for sc.Scan() {
			line := sc.Text()
			if len(line) < 1 {
				continue
			}
			dir := line[1:]
			mu.Lock()
			switch line[0] {
			case '+':
				if _, ok := stamps[dir]; !ok {
					stamps[dir] = stamp(dir)
					if fd >= 0 {
						mask := uint32(unix.IN_CREATE | unix.IN_DELETE | unix.IN_MOVED_FROM | unix.IN_MOVED_TO | unix.IN_CLOSE_WRITE | unix.IN_ATTRIB)
						if wd, err := unix.InotifyAddWatch(fd, abs(dir), mask); err == nil {
							wds[int32(wd)] = dir
							byDir[dir] = int32(wd)
						}
					}
				}
			case '-':
				if wd, ok := byDir[dir]; ok {
					unix.InotifyRmWatch(fd, uint32(wd))
					delete(byDir, dir)
					delete(wds, wd)
				}
				delete(stamps, dir)
			}
			mu.Unlock()
		}
		os.Exit(0) // the PC went away
	}()

	// inotify events.
	if fd >= 0 {
		go func() {
			buf := make([]byte, 64*1024)
			for {
				n, err := unix.Read(fd, buf)
				if err != nil || n <= 0 {
					return
				}
				mu.Lock()
				for off := 0; off+unix.SizeofInotifyEvent <= n; {
					ev := (*unix.InotifyEvent)(unsafe.Pointer(&buf[off]))
					name := ""
					if ev.Len > 0 {
						raw := buf[off+unix.SizeofInotifyEvent : off+unix.SizeofInotifyEvent+int(ev.Len)]
						name = strings.TrimRight(string(raw), "\x00")
					}
					if dir, ok := wds[ev.Wd]; ok && !strings.HasPrefix(name, tempPrefix) {
						changed[dir] = true
					}
					off += unix.SizeofInotifyEvent + int(ev.Len)
				}
				mu.Unlock()
			}
		}()
	}

	// Time stamps, and the report.
	w := bufio.NewWriter(out)
	for tick := 0; ; tick++ {
		time.Sleep(250 * time.Millisecond)
		mu.Lock()
		if tick%4 == 0 {
			for dir, old := range stamps {
				if now := stamp(dir); now != old {
					stamps[dir] = now
					changed[dir] = true
				}
			}
		}
		for dir := range changed {
			fmt.Fprintln(w, dir)
		}
		changed = map[string]bool{}
		mu.Unlock()
		if w.Flush() != nil {
			return
		}
	}
}
