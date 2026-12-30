package terrascale

import (
	"encoding/binary"
	"math/bits"
)

const (
	scanOnes  = 0x0101010101010101
	scanHighs = 0x8080808080808080
)

func scanStops(x uint64) uint64 {
	quote := x ^ scanOnes*'"'
	slash := x ^ scanOnes*'\\'
	return (x | (x-scanOnes*0x20)&^x | (quote-scanOnes)&^quote | (slash-scanOnes)&^slash) & scanHighs
}

func plainStop(c byte) bool {
	return c == '"' || c == '\\' || c < 0x20 || c >= 0x80
}

func plainEnd(b []byte, i int) int {
	for ; i+8 <= len(b); i += 8 {
		if stops := scanStops(binary.LittleEndian.Uint64(b[i:])); stops != 0 {
			return i + bits.TrailingZeros64(stops)>>3
		}
	}
	for i < len(b) && !plainStop(b[i]) {
		i++
	}
	return i
}

func plainTextEnd(s string, i int) int {
	for ; i+8 <= len(s); i += 8 {
		w := s[i : i+8]
		x := uint64(w[0]) | uint64(w[1])<<8 | uint64(w[2])<<16 | uint64(w[3])<<24 |
			uint64(w[4])<<32 | uint64(w[5])<<40 | uint64(w[6])<<48 | uint64(w[7])<<56
		if stops := scanStops(x); stops != 0 {
			return i + bits.TrailingZeros64(stops)>>3
		}
	}
	for i < len(s) && !plainStop(s[i]) {
		i++
	}
	return i
}
