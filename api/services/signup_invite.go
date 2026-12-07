package services

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"strings"
	"time"

	"github.com/ReelBolt/reelbolt/database"
	"gorm.io/gorm"
)

// HashSignupInviteCode is the lower-case hex SHA-256 of a code as an admin hands it out: trimmed
// and upper-cased, so it matches what the Inference API stored in signup_invites.code_hash.
func HashSignupInviteCode(code string) string {
	sum := sha256.Sum256([]byte(strings.ToUpper(strings.TrimSpace(code))))
	return hex.EncodeToString(sum[:])
}

// SignupInvites checks and consumes platform signup invite codes. The signup_invites table is owned by
// the Inference API's migrations; admins create and revoke codes there.
type SignupInvites interface {
	// Usable reports whether the code exists, is not revoked or expired and has a use left, without using it.
	Usable(code string, now time.Time) (bool, error)
	// Consume uses the code once, atomically; false when it is not usable any more.
	Consume(code string, now time.Time) (bool, error)
}

// GormSignupInvites is the production SignupInvites over database.DB.
type GormSignupInvites struct{}

const usableInviteWhere = "code_hash = ? AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > ?) AND used_count < max_uses"

func (GormSignupInvites) Usable(code string, now time.Time) (bool, error) {
	if strings.TrimSpace(code) == "" {
		return false, nil
	}
	var n int64
	err := database.DB.Table("signup_invites").Where(usableInviteWhere, HashSignupInviteCode(code), now).Count(&n).Error
	return n > 0, err
}

func (GormSignupInvites) Consume(code string, now time.Time) (bool, error) {
	if strings.TrimSpace(code) == "" {
		return false, nil
	}
	res := database.DB.Table("signup_invites").
		Where(usableInviteWhere, HashSignupInviteCode(code), now).
		UpdateColumn("used_count", gorm.Expr("used_count + 1"))
	return res.RowsAffected > 0, res.Error
}

var ErrSignupInviteUnusable = errors.New("signup invite is not usable")

type SignupInviteUse struct {
	Code string
	Now  time.Time
}

func consumeSignupInviteTx(tx *gorm.DB, use *SignupInviteUse) error {
	if use == nil {
		return nil
	}
	if strings.TrimSpace(use.Code) == "" {
		return ErrSignupInviteUnusable
	}
	res := tx.Table("signup_invites").
		Where(usableInviteWhere, HashSignupInviteCode(use.Code), use.Now).
		UpdateColumn("used_count", gorm.Expr("used_count + 1"))
	if res.Error != nil {
		return res.Error
	}
	if res.RowsAffected == 0 {
		return ErrSignupInviteUnusable
	}
	return nil
}
