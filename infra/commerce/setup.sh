#!/usr/bin/env bash
# Sets up the commerce API in AWS. Run it in AWS CloudShell, in the Mumbai region:
#   bash setup.sh
# It creates only commerce resources, asks before creating anything, and never prints a secret.
# It is safe to run again.
set -euo pipefail

REGION=ap-south-1
STACK=commerce-api
PREFIX=/commerce/api
LIVE_REF=dsoewwgokqzjlsvfgcei
export AWS_REGION=$REGION AWS_DEFAULT_REGION=$REGION AWS_PAGER=""
cd "$(dirname "$0")"

stop() { echo "Stopped: $1" >&2; exit 1; }

ask_secret() { # prompt -> REPLY, not shown while typing
  read -rsp "$1: " REPLY; echo
  [ -n "$REPLY" ] || stop "nothing was entered."
}

exists() { # stops when AWS doesn't answer, so a saved setting is never mistaken for a missing one
  local found
  found=$(aws ssm describe-parameters --parameter-filters "Key=Name,Values=$PREFIX/$1" --query 'Parameters[].Name' --output text) \
    || stop "AWS didn't say whether $1 is saved. Try again."
  [ -n "$found" ]
}

save() { # name, value, extra options
  aws ssm put-parameter --name "$PREFIX/$1" --type SecureString --value "$2" "${@:3}" > /dev/null
  echo "Saved $PREFIX/$1"
}

wants() { # name -> true when it should be entered
  exists "$1" || return 0
  read -rp "$1 is already saved. Replace it? [y/N] " answer
  [ "$answer" = y ]
}

echo "AWS account: $(aws sts get-caller-identity --query Account --output text), region: $REGION"
read -rp "Commerce Supabase address (https://....supabase.co): " SUPABASE_URL
SUPABASE_URL=${SUPABASE_URL%/}
[[ $SUPABASE_URL =~ ^https://([a-z0-9]{20})\.supabase\.co$ ]] || stop "that isn't a Supabase project address."
REF=${BASH_REMATCH[1]}
[ "$REF" != "$LIVE_REF" ] || stop "that is the live farm's project."

VPC=$(aws ec2 describe-vpcs --filters Name=is-default,Values=true --query 'Vpcs[0].VpcId' --output text)
[ "$VPC" != None ] || stop "this account has no default network. Tell Claude, so the setup can create one."
SUBNETS=$(aws ec2 describe-subnets --filters "Name=vpc-id,Values=$VPC" Name=map-public-ip-on-launch,Values=true \
  --query 'Subnets[].SubnetId' --output text | tr '\t' ',')
[ -n "$SUBNETS" ] || stop "the default network has no public subnets."

cat <<TEXT

This creates, for commerce only:
  - one small server (0.5 CPU, 1 GB, Fargate Spot), switched off until it is needed
  - a switch-off at 1 am India time every night, in case the server was left on
  - a private image store, a log, and three roles limited to commerce
  - three encrypted settings under $PREFIX/

Expected cost: about 1.3 US cents (1.2 rupees) for each hour the server is on, and a few cents a
month to store its files. Left on all month it would be about 10 US dollars. Prices move.
The live farm's server, settings and images are not changed.

TEXT
read -rp "Create it? Type yes: " answer
[ "$answer" = yes ] || stop "nothing was created."

if wants ConnectionStrings__Postgres; then
  read -rp "Session pooler host from Supabase (aws-...pooler.supabase.com): " DB_HOST
  DB_HOST=${DB_HOST##*@}       # The whole address works too: keep only the host.
  DB_HOST=${DB_HOST%%[:/]*}
  [[ $DB_HOST =~ ^[a-z0-9.-]+\.pooler\.supabase\.com$ ]] || stop "that isn't a Supabase pooler host."
  [[ $DB_HOST == *"-$REGION.pooler.supabase.com" ]] || stop "that database isn't in Mumbai ($REGION), where this server runs. A region can't be changed later, so create the Supabase project again in South Asia (Mumbai)."
  ask_secret "Password you set for mfm_api"
  [[ $REPLY =~ ^[A-Za-z0-9_-]{24,}$ ]] || stop "use a password of 24 or more letters, digits, - or _."
  # A wrong password would otherwise only show up as a server that never starts.
  if command -v psql > /dev/null; then
    PGPASSWORD=$REPLY PGCONNECT_TIMEOUT=15 psql -Xqtc "select 1" \
      "host=$DB_HOST port=5432 dbname=postgres user=mfm_api.$REF sslmode=require" > /dev/null \
      || stop "the database refused that login. Check the pooler host and the mfm_api password."
    echo "The database accepts this login."
  fi
  save ConnectionStrings__Postgres "Host=$DB_HOST;Port=5432;Database=postgres;Username=mfm_api.$REF;Password=$REPLY;SslMode=Require" --overwrite
fi

# Never replaced: saved brand keys could not be opened with a new one. AWS refuses to save it twice.
if exists Integrations__EncryptionKey; then
  echo "Keeping the existing encryption key."
else
  save Integrations__EncryptionKey "$(head -c 32 /dev/urandom | base64)"
fi

if wants TunnelToken; then
  ask_secret "Cloudflare token for the commerce tunnel"
  REPLY=${REPLY##* }           # The whole install command works too: the token is its last word.
  [[ $REPLY =~ ^eyJ[A-Za-z0-9+/=_-]{40,}$ ]] || stop "that isn't a tunnel token. It is a long text that starts with eyJ."
  save TunnelToken "$REPLY" --overwrite
fi
unset REPLY

# When a first attempt fails, AWS keeps an empty stack that can only be deleted.
STATUS=$(aws cloudformation describe-stacks --stack-name "$STACK" --query 'Stacks[0].StackStatus' --output text 2> /dev/null || true)
if [ "$STATUS" = ROLLBACK_COMPLETE ] || [ "$STATUS" = ROLLBACK_FAILED ]; then
  echo "Clearing what the last failed attempt left behind."
  aws cloudformation delete-stack --stack-name "$STACK"
  aws cloudformation wait stack-delete-complete --stack-name "$STACK"
fi

# Leave the provider alone when something else made it; keep it when this stack did.
PROVIDER=true
PROVIDERS=$(aws iam list-open-id-connect-providers --query 'OpenIDConnectProviderList[].Arn' --output text)
if [[ $PROVIDERS == *token.actions.githubusercontent.com* ]] &&
  ! aws cloudformation describe-stack-resource --stack-name "$STACK" --logical-resource-id GitHubProvider > /dev/null 2>&1; then
  PROVIDER=false
fi

# AWS keeps a setting from the last run unless it is given here, so a new default alone changes nothing.
SUBJECT="repo:microfarmmanager@356620132/MicroFarmManager-Backend@1378354475:ref:refs/heads/commerce"

if ! aws cloudformation deploy --stack-name "$STACK" --template-file stack.yml \
  --capabilities CAPABILITY_NAMED_IAM --no-fail-on-empty-changeset \
  --parameter-overrides "VpcId=$VPC" "SubnetIds=$SUBNETS" "SupabaseUrl=$SUPABASE_URL" "CreateGitHubProvider=$PROVIDER" "GitHubSubject=$SUBJECT"; then
  echo
  echo "AWS gave these reasons, newest first:"
  aws cloudformation describe-stack-events --stack-name "$STACK" --output text \
    --query "StackEvents[?contains(ResourceStatus, 'FAILED')].[LogicalResourceId, ResourceStatusReason]" | head -n 20 || true
  stop "send the lines above to Claude. They hold no passwords or keys."
fi

echo
echo "Done. Save this in the backend repo on GitHub as the secret COMMERCE_AWS_ROLE_ARN:"
aws cloudformation describe-stacks --stack-name "$STACK" --query "Stacks[0].Outputs[?OutputKey=='DeployRoleArn'].OutputValue" --output text
