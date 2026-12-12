# Runs on the AWS box, from the repository root, started by acta-run: the PostgreSQL conformance suite and Verify's
# check against the stack's database. Arguments replace both with one Verify command line, for example
# `run throughput endurance-1h`. However it ends, the results go to the stack's bucket.

source tools/Acta.Verify/aws/box.sh || exit 1
trap acta_save EXIT

verify() {
    dotnet run -c Release --project tools/Acta.Verify -p:ActaDashboardSkipNpm=true -- "$@" --db pg --output artifacts/verify
}

if [ $# -gt 0 ]; then
    verify "$@"
    exit
fi

# Two tests at a time: a rented database this small cannot open the connections of as many tests as the box would run.
dotnet test tests/Acta.Tests.Conformance.Postgres -c Release -p:ActaDashboardSkipNpm=true \
    --logger "trx;LogFileName=conformance-pg.trx" --results-directory artifacts/conformance \
    -- xUnit.MaxParallelThreads=2 xUnit.ParallelAlgorithm=conservative
conformance=$?
verify check
check=$?
echo "Conformance suite exit $conformance, Verify check exit $check."
[ "$conformance" -eq 0 ] && [ "$check" -eq 0 ]
