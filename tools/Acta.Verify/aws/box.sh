# Sourced on the AWS box, from the repository root: source tools/Acta.Verify/aws/box.sh
#
# Sets the variables Verify and the PostgreSQL conformance suite read. The database password is read from
# Secrets Manager with the box's own role, lives only in this shell's memory, and is written to no file and
# printed nowhere. README.md in this folder is the runbook.

if [ -z "${BASH_VERSION:-}" ]; then
    echo "Run bash first, then source this file."
    return 1
fi

source /etc/acta-box.env || return 1

# One field of the secret, read from a pipe so the value never appears in a process list.
acta_secret_field() {
    printf '%s' "$1" | python3 -c 'import json, sys; print(json.load(sys.stdin)[sys.argv[1]], end="")' "$2"
}

# A connection string value in single quotes, as Npgsql reads one that may hold ; = ' or ".
acta_quoted() {
    printf "'%s'" "${1//\'/\'\'}"
}

acta_secret="$(aws secretsmanager get-secret-value --secret-id "$ACTA_BOX_SECRET" --query SecretString --output text)" || return 1
acta_user="$(acta_secret_field "$acta_secret" username)" || return 1
acta_password="$(acta_secret_field "$acta_secret" password)" || return 1
acta_server="Host=$ACTA_BOX_DATABASE_HOST;Username=$(acta_quoted "$acta_user");Password=$(acta_quoted "$acta_password")"
acta_server="$acta_server;SSL Mode=VerifyFull;Root Certificate=/etc/acta-rds-ca.pem"

export ACTA_VERIFY_PG="$acta_server;Database=postgres"
export ACTA_VERIFY_PG_DESCRIPTION="$ACTA_BOX_DESCRIPTION"
export ACTA_TEST_PG="$acta_server;Database=$ACTA_BOX_TEST_DATABASE;Timeout=60"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
unset acta_secret acta_user acta_password acta_server

# Zips everything under artifacts/ and uploads it to the stack's bucket, where the terminal that drives the run
# fetches it.
acta_save() {
    local name
    name="acta-results-$(date -u +%Y%m%dT%H%M%SZ).zip"
    zip -qr "/tmp/$name" artifacts && aws s3 cp "/tmp/$name" "s3://$ACTA_BOX_BUCKET/results/$name" && rm "/tmp/$name"
}

echo "Database: $ACTA_BOX_DESCRIPTION"
echo "Set: ACTA_VERIFY_PG and ACTA_TEST_PG (TLS, certificate verified against /etc/acta-rds-ca.pem)."
echo "The stack deletes this box and its database at about $ACTA_BOX_ENDS."
