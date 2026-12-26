#!/usr/bin/env bash
mkdir -p TestResults
# Use a separate database for the image so integration tests can manage their own schema.
docker exec "$TDW_TEST_PG_CONTAINER" createdb -U postgres image_test
export ConnectionStrings__PostgreSql="${TDW_TEST_POSTGRES/todowizard_test/image_test}"
docker run --rm --network host -e ConnectionStrings__PostgreSql application:ci --migrate
container=$(docker run --network host -d -e ConnectionStrings__PostgreSql \
  -e ASPNETCORE_URLS=http://127.0.0.1:5080 application:ci)
trap 'docker logs "$container" > TestResults/container.log 2>&1; docker rm -f "$container" >/dev/null' EXIT
test "$(docker exec "$container" id -u)" -ne 0
export TDW_IMAGE_URL=http://127.0.0.1:5080
for endpoint in health/live health/ready service-worker.js service-worker-assets.js; do
  curl -fsS --retry 15 --retry-delay 2 --retry-connrefused --max-time 5 "$TDW_IMAGE_URL/$endpoint" >/dev/null
done

project=tests/ToDoWizard.Web.E2E
dotnet run --project "$project" -c Release --no-build -- install --with-deps --only-shell chromium firefox webkit
status=0
for engine in chromium firefox webkit; do
  filter=()
  if [[ "$engine" != chromium ]]; then
    filter+=(--filter 'TestCategory!=ChromiumOnly')
  fi
  TDW_BROWSER="$engine" dotnet test "$project" -c Release --no-build "${filter[@]}" \
    --logger trx --results-directory "TestResults/$engine" || status=1
done
exit "$status"
