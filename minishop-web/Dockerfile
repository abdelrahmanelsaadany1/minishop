# Stage 1: build the Angular app with Node. Stage 2: serve the finished files with nginx.
FROM node:24-alpine AS build
WORKDIR /app
COPY package*.json ./
RUN npm ci
COPY . .
RUN npx ng build

FROM nginx:alpine
COPY --from=build /app/dist/minishop-web/browser /usr/share/nginx/html
EXPOSE 80
