#!/bin/bash

# Run with dev or test before exercising the Strategy cache locally.
# Staging and production table creation is managed by template.yaml.
set -euo pipefail

if [ "$#" -ne 1 ]; then
    printf 'Usage: %s <dev|test>\n' "$(basename "$0")" >&2
    exit 2
fi

case "$1" in
    dev) endpoint_url='http://127.0.0.1:8000' ;;
    test) endpoint_url='http://127.0.0.1:8001' ;;
    *)
        printf 'Use dev or test for the local DynamoDB target.\n' >&2
        exit 2
        ;;
esac

table_name="ttleague-strategy-$1"

aws_local_dynamodb() {
    env -u AWS_PROFILE -u AWS_DEFAULT_PROFILE -u AWS_SESSION_TOKEN -u AWS_SECURITY_TOKEN \
        AWS_ACCESS_KEY_ID=local AWS_SECRET_ACCESS_KEY=local AWS_EC2_METADATA_DISABLED=true \
        AWS_CONFIG_FILE=/dev/null AWS_SHARED_CREDENTIALS_FILE=/dev/null \
        NO_PROXY=127.0.0.1 no_proxy=127.0.0.1 \
        aws --no-cli-pager --region eu-west-2 --endpoint-url "$endpoint_url" dynamodb "$@"
}

describe_strategy_table() {
    aws_local_dynamodb describe-table --table-name "$table_name" --output text --query \
        "Table.[TableStatus, length(KeySchema),
            length(KeySchema[?AttributeName=='PK' && KeyType=='HASH']),
            length(KeySchema[?AttributeName=='SK' && KeyType=='RANGE']),
            length(AttributeDefinitions),
            length(AttributeDefinitions[?AttributeName=='PK' && AttributeType=='S']),
            length(AttributeDefinitions[?AttributeName=='SK' && AttributeType=='S']),
            length(GlobalSecondaryIndexes || \`[]\`), length(LocalSecondaryIndexes || \`[]\`)]"
}

outcome='Verified existing'
if ! table_schema="$(describe_strategy_table 2>&1)"; then
    if [[ "$table_schema" != *ResourceNotFoundException* ]]; then
        printf 'Could not describe %s at %s: %s\n' "$table_name" "$endpoint_url" "$table_schema" >&2
        exit 1
    fi

    if create_output="$(aws_local_dynamodb create-table --table-name "$table_name" \
        --billing-mode PAY_PER_REQUEST \
        --attribute-definitions AttributeName=PK,AttributeType=S AttributeName=SK,AttributeType=S \
        --key-schema AttributeName=PK,KeyType=HASH AttributeName=SK,KeyType=RANGE 2>&1)"; then
        outcome='Created'
    elif [[ "$create_output" != *ResourceInUseException* ]]; then
        printf 'Could not create %s at %s: %s\n' "$table_name" "$endpoint_url" "$create_output" >&2
        exit 1
    fi
    aws_local_dynamodb wait table-exists --table-name "$table_name"
    table_schema="$(describe_strategy_table)"
elif [[ "$table_schema" == CREATING$'\t'* || "$table_schema" == UPDATING$'\t'* ]]; then
    aws_local_dynamodb wait table-exists --table-name "$table_name"
    table_schema="$(describe_strategy_table)"
fi

if [[ "$table_schema" != $'ACTIVE\t2\t1\t1\t2\t1\t1\t0\t0' ]]; then
    printf 'Expected %s at %s to be ACTIVE with string PK (HASH), string SK (RANGE), and no indexes.\n' \
        "$table_name" "$endpoint_url" >&2
    exit 1
fi

printf '%s %s at %s.\n' "$outcome" "$table_name" "$endpoint_url"
