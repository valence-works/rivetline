FROM rivetline-base
COPY --from=rivetline-packages /*.nupkg /app/profile/packages/
COPY --from=rivetline-packages /nuplane.lock.json /profile-desired.json /app/profile/
COPY shells.json /app/profile/shells.json
