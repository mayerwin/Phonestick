package main

import (
	"bufio"
	"encoding/binary"
	"io"
	"os"
	"strconv"
	"strings"
	"sync"
)

// fetch reads parts of files for the PC, many at once, each in one round trip (no open,
// read and close as separate requests). The PC asks ahead for the parts Explorer is about
// to read (see SftpHeads on the PC). Read only: it never changes a file.
//
// Stdin, one request a line: "ID OFF:LEN,OFF:LEN,... PATH" (path relative to root, raw
// bytes to the end of the line). Stdout, one frame a request, in the order they finish:
// id (4 bytes), ok (4: 1 or 0), number of parts (4), then for each part its offset (8),
// length (4) and bytes. A part past the end of the file comes back shorter, or empty.
func fetch(root string, in io.Reader, out io.Writer) {
	os.Chdir(root)
	var mu sync.Mutex
	w := bufio.NewWriterSize(out, 1<<20)
	jobs := make(chan string, 256)
	var wg sync.WaitGroup
	for i := 0; i < 16; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for line := range jobs {
				frame := fetchOne(line)
				if frame == nil {
					continue
				}
				mu.Lock()
				w.Write(frame)
				if len(jobs) == 0 {
					w.Flush() // nothing more coming right now: send what is ready
				}
				mu.Unlock()
			}
		}()
	}
	sc := bufio.NewScanner(in)
	sc.Buffer(make([]byte, 64*1024), 1<<20)
	for sc.Scan() {
		jobs <- sc.Text()
	}
	close(jobs)
	wg.Wait()
	mu.Lock()
	w.Flush()
	mu.Unlock()
}

func fetchOne(line string) []byte {
	parts := strings.SplitN(line, " ", 3)
	if len(parts) != 3 {
		return nil
	}
	id, err := strconv.ParseUint(parts[0], 10, 32)
	if err != nil {
		return nil
	}
	var ranges [][2]int64
	for _, r := range strings.Split(parts[1], ",") {
		ol := strings.SplitN(r, ":", 2)
		if len(ol) != 2 {
			continue
		}
		off, e1 := strconv.ParseInt(ol[0], 10, 64)
		n, e2 := strconv.ParseInt(ol[1], 10, 64)
		if e1 != nil || e2 != nil || off < 0 || n < 0 || n > 1<<20 {
			continue
		}
		ranges = append(ranges, [2]int64{off, n})
	}
	head := make([]byte, 12)
	binary.BigEndian.PutUint32(head[0:], uint32(id))
	f, err := os.Open(parts[2])
	if err != nil {
		return head // ok 0, no parts
	}
	defer f.Close()
	binary.BigEndian.PutUint32(head[4:], 1)
	binary.BigEndian.PutUint32(head[8:], uint32(len(ranges)))
	frame := head
	for _, r := range ranges {
		buf := make([]byte, r[1])
		got, _ := f.ReadAt(buf, r[0])
		var ph [12]byte
		binary.BigEndian.PutUint64(ph[0:], uint64(r[0]))
		binary.BigEndian.PutUint32(ph[8:], uint32(got))
		frame = append(frame, ph[:]...)
		frame = append(frame, buf[:got]...)
	}
	return frame
}
