package main

import (
	"strings"
)

const snapshotID = "00000000000000000000000001"

func initial() (Board, error) {
	d, e := snapshots.Query().First()
	if e != nil {
		return Board{}, e
	}
	if d != nil {
		return d.Data, nil
	}
	b := blank()
	prior, e := strokes.Query().First()
	if prior != nil || e != nil {
		return b, e
	}
	b.Scene = key(now())
	landscape(b.Colors)
	if _, e = snapshots.InsertWithID(snapshotID, b); e != nil {
		d, e := snapshots.Get(snapshotID, nil)
		if e != nil || d == nil {
			return Board{}, e
		}
		return d.Data, nil
	}
	return b, nil
}

func abs(n int) int {
	if n < 0 {
		return -n
	}
	return n
}
func landscape(p []byte) {
	dot := func(x, y int, c byte) { p[y*128+x] = c }
	for y := 9; y <= 70; y++ {
		for x := 22; x <= 106; x++ {
			u, v := x-64, y-39
			if u*u*9+v*v*16 > 14680 {
				continue
			}
			c := byte(3)
			switch {
			case y >= 48:
				c = 4
			case y >= 40:
				c = 15
			case y >= 36:
				c = 12
			case y >= 32:
				c = 13
			case y >= 26:
				c = 4
			}
			if (x-73)*(x-73)+(y-28)*(y-28) <= 81 {
				c = 9
				if y < 30 {
					c = 0
				}
			}
			if y < 48 {
				for _, peak := range [][2]int{{31, 35}, {49, 26}, {64, 38}, {89, 31}, {100, 41}} {
					h := y - peak[1]
					dx := x - peak[0]
					if h < abs(dx) {
						continue
					}
					c = 3
					if dx > h/4+(y%3)-1 {
						c = 4
					}
					if h <= 4+(x*7%3) {
						c = 1
						if dx >= 0 {
							c = 0
						}
					}
				}
			} else {
				if y%3 == 0 && (x*13+y*5)%17 < 7 {
					c = 5
				}
				if y < 66 && abs(x-73+(y*3%5)-2) < (67-y)/2+1 && y%4 != 0 {
					c = 15
					if y%3 == 1 {
						c = 9
					}
					if y%3 == 0 {
						c = 0
					}
				}
				if y > 49+(x-26)/4 && x < 64 || y > 50+(103-x)/3 && x > 75 {
					c = 6
				}
				if y > 52+(x-26)/3 && x < 64 || y > 53+(103-x)/2 && x > 75 {
					c = 3
				}
			}
			dot(x, y, c)
		}
	}
	for _, s := range [][2]int{{42, 21}, {54, 18}, {62, 12}, {82, 17}, {93, 24}, {36, 25}, {68, 17}, {57, 23}, {47, 16}, {60, 21}, {85, 27}, {76, 14}} {
		x, y := s[0], s[1]
		dot(x, y, 0)
		if x%3 == 0 {
			dot(x-1, y, 5)
			dot(x+1, y, 5)
			dot(x, y-1, 5)
			dot(x, y+1, 5)
		}
	}
	for _, tree := range [][3]int{{24, 49, 14}, {31, 53, 23}, {38, 56, 17}, {46, 58, 12}, {51, 61, 9}, {88, 58, 15}, {95, 54, 23}, {102, 51, 15}, {80, 61, 9}} {
		x, y, h := tree[0], tree[1], tree[2]
		for j := 0; j < h; j++ {
			w := j / 4
			if j%5 == 0 && w > 0 {
				w--
			}
			if j >= h-2 {
				w = 0
			}
			for i := -w; i <= w; i++ {
				c := byte(3)
				if i == w && w > 0 && j%5 != 0 {
					c = 6
				}
				dot(x+i, y-h+j, c)
			}
		}
	}
	for _, spark := range [][2]int{{20, 27}, {15, 42}, {107, 25}, {112, 38}, {94, 13}, {36, 12}, {31, 63}, {98, 61}} {
		x, y := spark[0], spark[1]
		for j := -2; j <= 2; j++ {
			dot(x+j, y, 4)
			dot(x, y+j, 4)
		}
		dot(x, y, 5)
	}
}

func strokeKey(id string, t int64) string {
	if len(id) != 26 {
		return ""
	}
	var ms int64
	for i := 0; i < len(id); i++ {
		v := strings.IndexByte("0123456789ABCDEFGHJKMNPQRSTVWXYZ", id[i])
		if v < 0 {
			return ""
		}
		if i < 10 {
			ms = ms*32 + int64(v)
		}
	}
	if ms < t-86400000 || ms > t+5000 {
		return ""
	}
	return key(ms) + id[10:]
}
