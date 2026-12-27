// Needs a Linux agent with Docker.
pipeline {
    agent any

    options {
        timeout(time: 20, unit: 'MINUTES')
        buildDiscarder(logRotator(numToKeepStr: '20'))
    }

    environment {
        IMAGE = "storage-db:${env.BUILD_NUMBER}"
        CONTAINER = "storage-db-test-${env.BUILD_TAG.replaceAll('[^A-Za-z0-9_.-]', '-')}"
    }

    stages {
        stage('Build image') {
            steps {
                sh 'docker build --pull -t "$IMAGE" .'
            }
        }

        stage('Smoke test') {
            steps {
                // Everything runs inside the container, so no ports are published on the agent.
                sh '''
                    set -eu
                    docker run -d --name "$CONTAINER" "$IMAGE"
                    for i in $(seq 1 60); do
                        status=$(docker inspect -f '{{.State.Health.Status}}' "$CONTAINER")
                        [ "$status" = healthy ] && break
                        sleep 2
                    done
                    [ "$status" = healthy ]

                    in_app() { docker exec "$CONTAINER" curl -fsS "$@"; }
                    in_app http://localhost:8180/ > /dev/null
                    in_app -H 'Content-Type: application/json' -d '{"name":"Smoke test"}' http://localhost:8180/api/items
                    # rendering a sticker exercises the native SkiaSharp library and the fonts
                    in_app -o /dev/null http://localhost:8180/api/items/1/sticker.png
                    in_app -k -o /dev/null https://localhost:8443/api/settings
                '''
            }
            post {
                failure {
                    sh 'docker logs "$CONTAINER" || true'
                }
                always {
                    sh 'docker rm -f -v "$CONTAINER" || true'
                }
            }
        }
    }
}
