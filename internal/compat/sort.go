package compat

import "strconv"

// NaturalLess orders file paths the way TorrServer (MatriX.147 and later, including the live
// MatriX.152) orders them before numbering: the common byte prefix of both strings is skipped,
// moved back to the start of a number it ends inside ("Episode 1" vs "Episode 10"), and then the
// numbers that follow are compared by value, a number sorting before anything that is not one.
// Equal numbers and the non-numeric case fall back to a byte-wise comparison of the remainders.
//
// Only ASCII digits count as digits (TorrServer tests single bytes), and a run of digits too long
// for an int is not treated as a number, as there.
func NaturalLess(a, b string) bool {
	n := commonPrefixLen(a, b)
	for n > 0 && isDigit(a[n-1]) {
		n--
	}
	ra, rb := a[n:], b[n:]
	na, okA := leadingNumber(ra)
	nb, okB := leadingNumber(rb)
	switch {
	case okA && okB:
		if na == nb {
			return ra < rb
		}
		return na < nb
	case okA:
		return true
	case okB:
		return false
	default:
		return ra < rb
	}
}

func commonPrefixLen(a, b string) int {
	n := min(len(a), len(b))
	for i := 0; i < n; i++ {
		if a[i] != b[i] {
			return i
		}
	}
	return n
}

func isDigit(c byte) bool { return c >= '0' && c <= '9' }

func leadingNumber(s string) (int, bool) {
	i := 0
	for i < len(s) && isDigit(s[i]) {
		i++
	}
	if i == 0 {
		return 0, false
	}
	v, err := strconv.Atoi(s[:i])
	if err != nil {
		return 0, false
	}
	return v, true
}
