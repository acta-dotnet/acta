# Lists what could still cost money in this region after a run. Run it from the terminal that drove the run,
# while still signed in: bash tools/Acta.Verify/aws/leftovers.sh
# Every table should be empty once the stack is deleted; the limited sign-in's own stack and bucket, which cost
# nothing, are left out. It reads and never deletes.

echo "Stacks:"
aws cloudformation list-stacks --output table \
    --query "StackSummaries[?StackStatus!='DELETE_COMPLETE' && StackName!='acta-verify-access'].[StackName,StackStatus]"
echo "Databases:"
aws rds describe-db-instances --query 'DBInstances[].[DBInstanceIdentifier,DBInstanceClass,DBInstanceStatus]' --output table
echo "Database snapshots:"
aws rds describe-db-snapshots --query 'DBSnapshots[].[DBSnapshotIdentifier,SnapshotType,Status]' --output table
echo "Boxes:"
aws ec2 describe-instances --filters Name=instance-state-name,Values=pending,running,stopping,stopped \
    --query 'Reservations[].Instances[].[InstanceId,InstanceType,State.Name]' --output table
echo "Disks:"
aws ec2 describe-volumes --query 'Volumes[].[VolumeId,Size,State]' --output table
echo "Public addresses:"
aws ec2 describe-addresses --query 'Addresses[].[PublicIp,AllocationId]' --output table
echo "NAT gateways:"
aws ec2 describe-nat-gateways --filter Name=state,Values=pending,available \
    --query 'NatGateways[].[NatGatewayId,State]' --output table
echo "Secrets:"
aws secretsmanager list-secrets --query 'SecretList[].[Name]' --output table
echo "Buckets:"
aws s3api list-buckets --query "Buckets[?!starts_with(Name, 'acta-verify-access-')].[Name]" --output table
