package main

import (
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

func cmdGenMLDSAKey(args []string, stdout io.Writer) error {
	var (
		outPath string
		id      = "release-mldsa"
		force   bool
	)
	fs := newFlagSet("gen-mldsa-key",
		"Create the ML-DSA-65 release keypair that accompanies the Ed25519 key.\n\n"+
			"The private key (a 32-byte seed, hex) is written to a file and never printed.", stdout)
	fs.StringVar(&outPath, "out", "", "file to write the private key to (created mode 0600)")
	fs.StringVar(&id, "id", id, "key id recorded in the public stamp, for the log")
	fs.BoolVar(&force, "force", false, "overwrite an existing key file")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if strings.TrimSpace(outPath) == "" {
		return errors.New("-out is required: the private key is only ever written to a file")
	}
	if id == "" || strings.ContainsAny(id, ": \t") {
		return fmt.Errorf("-id %q must be non-empty and must not contain a colon or a space", id)
	}
	priv, err := update.GenerateMLDSAKey()
	if err != nil {
		return fmt.Errorf("generate the ML-DSA keypair: %w", err)
	}
	if err := writeNewFile(outPath, []byte(hex.EncodeToString(priv.Bytes())+"\n"), force); err != nil {
		return err
	}
	fmt.Fprintf(stdout, "private key written to %s (mode 0600, not printed)\n\n", outPath)
	fmt.Fprintf(stdout, "environment \"release\", secret:\n\n  RUNNER_MANIFEST_MLDSA_SIGNING_KEY = <the contents of %s>\n\n", outPath)
	fmt.Fprintf(stdout, "build stamp for update.ReleaseMLDSAKeyHex:\n\n  %s:%s\n", id, hex.EncodeToString(priv.PublicKey().Bytes()))
	return nil
}

func cmdSignMLDSA(args []string, stdout io.Writer) error {
	var (
		manifestPath string
		outPath      string
		keyFile      string
		keyEnv       string
	)
	fs := newFlagSet("sign-mldsa",
		"Write the detached ML-DSA-65 signature (<manifest>.mldsa.sig) over the manifest's bytes.\n\n"+
			"It sits beside the Ed25519 <manifest>.sig; a runner without an ML-DSA key ignores it.", stdout)
	fs.StringVar(&manifestPath, "manifest", "", "the manifest document to sign (required)")
	fs.StringVar(&outPath, "out", "", "where to write the signature; default <manifest>.mldsa.sig")
	fs.StringVar(&keyFile, "key-file", "", "file holding the ML-DSA private key seed (hex or base64)")
	fs.StringVar(&keyEnv, "key-env", "", "environment variable holding the ML-DSA private key seed (preferred)")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if strings.TrimSpace(manifestPath) == "" {
		return errors.New("-manifest is required")
	}
	if outPath == "" {
		outPath = manifestPath + update.PQSignatureSuffix
	}
	raw, err := os.ReadFile(manifestPath)
	if err != nil {
		return fmt.Errorf("read %s: %w", manifestPath, err)
	}
	if _, err := update.ParseManifest(raw); err != nil {
		return fmt.Errorf("refusing to sign %s: %w", manifestPath, err)
	}
	priv, err := update.LoadMLDSAPrivateKey(keyFile, keyEnv)
	if err != nil {
		return err
	}
	sig, err := update.SignManifestMLDSA(raw, priv)
	if err != nil {
		return fmt.Errorf("sign: %w", err)
	}
	if err := os.WriteFile(outPath, []byte(update.EncodePQSignature(sig)), 0o644); err != nil {
		return fmt.Errorf("write %s: %w", outPath, err)
	}
	fmt.Fprintf(stdout, "signed %s with %s\n", outPath, update.AlgMLDSA65)
	return nil
}

func cmdVerifyMLDSA(args []string, stdout io.Writer) error {
	var manifestPath, sigPath, publicKey string
	fs := newFlagSet("verify-mldsa", "Verify <manifest>.mldsa.sig against an ML-DSA-65 public key (<id>:<hex>).", stdout)
	fs.StringVar(&manifestPath, "manifest", "", "the manifest document (required)")
	fs.StringVar(&sigPath, "sig", "", "the signature file; default <manifest>.mldsa.sig")
	fs.StringVar(&publicKey, "public-key", "", "the ML-DSA-65 public key (required)")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if strings.TrimSpace(manifestPath) == "" || strings.TrimSpace(publicKey) == "" {
		return errors.New("-manifest and -public-key are required")
	}
	if sigPath == "" {
		sigPath = manifestPath + update.PQSignatureSuffix
	}
	raw, err := os.ReadFile(manifestPath)
	if err != nil {
		return fmt.Errorf("read %s: %w", manifestPath, err)
	}
	sig, err := os.ReadFile(sigPath)
	if err != nil {
		return fmt.Errorf("read %s: %w", sigPath, err)
	}
	key, err := update.ParsePQPublicKey(publicKey)
	if err != nil {
		return fmt.Errorf("-public-key: %w", err)
	}
	if err := update.VerifyPQSignature(raw, sig, update.PQKeySet{key}); err != nil {
		return err
	}
	fmt.Fprintf(stdout, "%s verifies against %s\n", sigPath, key.ID)
	return nil
}
