# Acta Verify on AWS

One CloudFormation template that rents a PostgreSQL database and a box in AWS for a few hours, so Verify and the conformance suite run against RDS for PostgreSQL.
A run is driven from a terminal with the AWS CLI, by a person, a script or an AI assistant, through a sign-in that can start and stop this one stack and nothing else.
No AWS access key is created, on your machine or anywhere else: the CLI signs in through the browser and its session ends by itself.
Running Verify locally needs none of this; [the Verify README](../README.md) covers that, and its "A PostgreSQL server of your own" group says what differs on a server Verify did not start.

## Files

| File | What it is |
|---|---|
| `access.yaml` | Created once by an administrator: the limited sign-in and the bucket for the approved template. |
| `budget.yaml` | Created once by an administrator, on an account that can be charged: the spend alert. |
| `stack.yaml` | The template of a run: network, database, box, bucket, timer. |
| `prices.mjs` | Prints the stack's cost from AWS's public price list. Needs Node.js and no AWS account. |
| `run.sh` | Runs on the box: the conformance suite and Verify's `check`, then the results go to the bucket. |
| `box.sh` | Sourced by `run.sh`: reads the database password into memory and sets the variables Verify and the conformance suite read. |
| `leftovers.sh` | Run after a run: lists what could still cost money. |

## Cost

- `node tools/Acta.Verify/aws/prices.mjs` prints the current prices for Frankfurt in USD, the currency AWS bills in; `--region eu-north-1` prices Stockholm, and `--database`, `--box` and `--hours` price other sizes and lengths.
  Run it before every start.
- From the price list published 2026-12-11, the default sizes cost 0.18 USD an hour: 1.46 USD for 8 hours, and at most 2.00 USD more when every vCPU runs flat out the whole time, which burstable sizes bill as CPU credits.
- The database and the box cost money by the hour.
  The network, the roles, the timer and its log are free; the password secret and the bucket cost cents.
  The limited sign-in and the spend alert cost nothing.
- The timer deletes the database and the box `MaxHours` after the database was created: 8 by default, 72 at most, and it cannot be switched off.
  The box also shuts itself down on its own clock, and for this box off means terminated.
  What is left then costs nothing and waits for the stack to be deleted.
- The spend alert, `budget.yaml`, mails `AlertEmail` when the account's month passes half of `BudgetUsd`, and again at the whole, between runs too.
  AWS's billing data is up to a day late, so the alert reports a charge and does not prevent one.
  The timer is the guard.
- An account on AWS's Free plan is not billed: AWS suspends it when its credits are used up.
  The spend alert is for an account on the Paid plan.
- A stack nobody deleted and no timer guarded would cost about 133 USD a month.

## What the stack makes

- **Network:** a private network of its own.
  The box's subnet reaches the internet; the database's two subnets do not.
  There is no NAT gateway.
- **Database:** RDS for PostgreSQL, Single-AZ, 20 GB gp3, encrypted at rest, with no public address and no backups.
  It accepts connections from the box only, and only over TLS.
  AWS generates the administrator password and keeps it in Secrets Manager; it is in no template, parameter, file or log.
- **Box:** one Amazon Linux machine with git and the .NET SDK.
  Nothing can open a connection to it: there is no SSH port and no key pair, and commands reach it through Systems Manager.
  Its role allows three things: being reached through Systems Manager, reading this database's password, and reading and writing this stack's bucket.
  It holds no access key, its disk is encrypted, and its metadata service asks for a session token (IMDSv2).
- **Bucket:** carries the source to the box and the results back.
  Private, encrypted, TLS only; an object left in it expires after a week.
- **Timer:** a function that runs every 15 minutes and may do two things: delete this database and terminate this box.

## The limited sign-in

An administrator creates it once from `access.yaml`.
It stays between runs.
It makes:

- **A bucket for the approved template.**
  The administrator uploads `stack.yaml` there, and a changed `stack.yaml` counts only once it is uploaded again.
- **A user, `acta-verify-operator`,** with no access key and no password.
  The administrator gives it a console password and a multi-factor device.
- **A role that CloudFormation works as** while it builds the stack.
  It may create what `stack.yaml` describes: a box only in the types the template offers, one database only in the classes the template offers, and roles only inside a boundary.
  The boundary holds the stack's roles to the box's channel to Systems Manager, a database password made by AWS, the stack's bucket and timer log, and the end of its database and its box.

The user may do five things:

- sign in from the CLI;
- create one stack, named `acta-verify`, from the uploaded template and through that role, and delete it;
- read and write that stack's bucket;
- run commands on that stack's box;
- read what the stack made and its logs, and what `leftovers.sh` lists.

A mistake in a script or by an assistant, or a session in the wrong hands, therefore cannot rent anything but the approved stack, change what that stack is, change anything else in the account, or give itself more rights.
Beyond the stack it reads names and states, and the results of commands sent through Systems Manager.

To remove the limited sign-in, empty the template bucket and delete the stack `acta-verify-access`.

## Before the first run

- An AWS account with multi-factor authentication on its sign-in.
  No step here needs an access key on an account whose IAM users can have a console password.
  AWS advises working as an administrator user rather than as the root user; its guide "Set up an administrative user" shows how.
- AWS CLI 2.32 or later on the machine that drives the run.
- The limited sign-in.
  As an administrator in the console, in the region the run will use: CloudFormation, "Create stack", "With new resources", "Upload a template file", `access.yaml`.
  Name it `acta-verify-access`, tick the box that acknowledges the stack creates IAM resources, and submit.
  The region is the one in the console's address, and the region selector, top right, changes it; an account opened through AWS's simpler sign-up has one region, the one its project was given, and no selector.
  Its "Outputs" tab then has two links:
  - `Operator` opens the user.
    Enable console access with a password, and assign a multi-factor device.
    Leave "User must create new password at next sign-in" off: the user may not change its own password.
  - `Upload` opens the template bucket.
    Upload `stack.yaml`, and again whenever it changes.
- The spend alert, on an account that can be charged: `budget.yaml` the same way, under the name `acta-verify-budget`, with `AlertEmail` filled in.
  A budget covers the whole account whatever region it is created in, and CloudFormation does not offer budgets in every region: US East (N.
  Virginia), `us-east-1`, has them, Europe (Stockholm) does not.
- An account opened through AWS's simpler sign-up gives an IAM user no console password, only an access key, so `acta-verify-operator` cannot sign in there.
  Drive the run from CloudShell, the terminal in the console, instead: it needs no installed CLI and leaves no credential on a machine.
  It works with the rights of whoever is signed in, so a person pastes the commands and nobody else is given the session; the stack is still built through the limited role.
  Skip "Sign in and out", and bring files in and out with CloudShell's "Actions" menu.
  The other way on such an account, when a script or an assistant must drive the run from a machine of yours, is an access key for `acta-verify-operator`, created for one run, stored with `aws configure --profile acta-verify`, and deleted in the console and from that profile as soon as the run is over.
- These are the only steps in the console.
  The templates work in any region, the limited sign-in in the region it was created in.
- An account on AWS's Free plan refuses the default sizes, and the stack then fails with "This instance size isn't available with free plan accounts".
  Create it with `db.t4g.micro` and `m7i-flex.large`, which that plan allows.
  The database then has 1 GB of memory: the run is several times slower, and a test with a fixed time limit can fail for that alone, so repeat a failed test by itself before reading it as a defect.

## Sign in and out

```bash
aws configure set region eu-central-1 --profile acta-verify
aws login --profile acta-verify
export AWS_PROFILE=acta-verify
aws sts get-caller-identity --query Arn --output text
```

- `aws login` opens the browser.
  Sign in there as `acta-verify-operator`, never with an administrator session the browser may offer: the terminal gets the rights of whoever signs in.
  The last line must name `acta-verify-operator`.
- The first line writes the region into the profile, the one `acta-verify-access` was created in; it stores no credential.
- The session renews itself every 15 minutes and ends after 12 hours at most.
  `aws logout` ends it at once.
- The session is kept on that machine until it ends, so sign out when the run is over.

## Run

1. **Bundle the commit.**
   In a clean worktree of the commit under test: `git bundle create acta.bundle HEAD`.
   The box clones exactly that commit, so Verify records it.
2. **Print the price.**
   `node tools/Acta.Verify/aws/prices.mjs`.
3. **Sign in,** as above.
   The steps below read the two stacks' outputs through one helper:

   ```bash
   output() { aws cloudformation describe-stacks --stack-name "$1" --query "Stacks[0].Outputs[?OutputKey=='$2'].OutputValue" --output text; }
   ```

4. **Check the template.**
   `diff` prints nothing when the uploaded file is this commit's; otherwise an administrator uploads it again.
   `validate-template` rents nothing.

   ```bash
   template=$(output acta-verify-access TemplateUrl)
   aws s3 cp "s3://$(output acta-verify-access TemplateBucket)/stack.yaml" - | diff --strip-trailing-cr - tools/Acta.Verify/aws/stack.yaml
   aws cloudformation validate-template --template-url "$template" --query Description
   ```

5. **Create the stack.**
   The database takes the longest.
   Another size goes in as `--parameters ParameterKey=DatabaseClass,ParameterValue=db.t4g.micro`.

   ```bash
   aws cloudformation create-stack --stack-name acta-verify --template-url "$template" \
       --role-arn "$(output acta-verify-access StackRole)" --capabilities CAPABILITY_IAM
   aws cloudformation wait stack-create-complete --stack-name acta-verify
   ```

   A stack that fails rolls back and leaves nothing running.
   This names the reason, and the failed stack is then deleted as in step 9:

   ```bash
   aws cloudformation describe-stack-events --stack-name acta-verify --output text \
       --query "StackEvents[?contains(ResourceStatus, 'FAILED')].[LogicalResourceId, ResourceStatusReason]"
   ```

6. **Upload the bundle.**

   ```bash
   bucket=$(output acta-verify BucketName)
   aws s3 cp acta.bundle "s3://$bucket/acta.bundle"
   ```

7. **Run.**
   `acta-run` starts the run and returns; `acta-log` prints its last lines and whether it is still going.
   A box that has only just started may not have reported to Systems Manager yet: `send-command` then answers `InvalidInstanceId`, and works a minute later.

   ```bash
   box=$(output acta-verify BoxId)
   on_box() {
       local id
       id=$(aws ssm send-command --instance-ids "$box" --document-name AWS-RunShellScript --parameters "commands=$1" \
           --query Command.CommandId --output text) || return
       aws ssm wait command-executed --command-id "$id" --instance-id "$box"
       aws ssm get-command-invocation --command-id "$id" --instance-id "$box" \
           --query '[StandardOutputContent, StandardErrorContent]' --output text
   }
   on_box acta-run
   on_box acta-log
   ```

8. **Take the results.**
   The run leaves one zip under `results/` in the bucket.

   ```bash
   aws s3 sync "s3://$bucket/results" artifacts/aws
   ```

9. **Delete.**
   A stack whose bucket still holds an object deletes everything but the bucket: empty it and delete again.

   ```bash
   aws s3 rm "s3://$bucket" --recursive
   aws cloudformation delete-stack --stack-name acta-verify
   aws cloudformation wait stack-delete-complete --stack-name acta-verify
   ```

10. **Check, and sign out.**
    Every table should be empty.
    A day later an administrator's "Billing and Cost Management" shows what the run cost.

    ```bash
    bash tools/Acta.Verify/aws/leftovers.sh
    aws logout
    ```

## On the box

- `acta-run` starts one run as `ec2-user`, detached from the command that asked for it.
  It waits until the box has installed its tools, clones the uploaded commit into `~/acta`, and runs that commit's `tools/Acta.Verify/aws/run.sh`.
  A second `acta-run` is refused while one is going.
- `run.sh` runs the PostgreSQL conformance suite, two tests at a time so the smallest database keeps up with their connections, then Verify's `check`.
  Arguments to `acta-run` replace both with one Verify command line.
- `acta-log 200` prints more lines.
  While the box is still installing its tools, `acta-log` prints the end of that log instead.
- `box.sh` reads the database password from Secrets Manager into the shell's memory and sets `ACTA_VERIFY_PG`, `ACTA_VERIFY_PG_DESCRIPTION` and `ACTA_TEST_PG`, each with `SSL Mode=VerifyFull` and AWS's certificate bundle.
  It prints when the stack deletes the box.
- The conformance suite runs in the database `acta_test`, which the stack creates, and makes its own schema on first run.
- `check` runs every scenario briefly.
  Its verdict rests on correctness, so a small box passes with smaller numbers.
  `on_box "acta-run run throughput endurance"` adds the four-worker ladder at `release` timings, which finds the rate this box and database hold, and the endurance run, which also fails when the database's dead rows grow past the limit its file writes.
- Both build with `-p:ActaDashboardSkipNpm=true`, which skips the dashboard's npm build; the box has no Node.js.
- However the run ends, `run.sh` zips `artifacts/`, Verify's bundles and the conformance results, into the bucket.
