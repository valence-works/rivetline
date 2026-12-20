# Private web image only. The operator supplies a separate reviewed build context.
FROM cloud
# Downloaded archives can be owner-only. Keep the profile root-owned and readable by the web user.
COPY --from=profile --chmod=u=rwX,go=rX / /opt/rivetline/profile/
ENV Cloud__ApplicationProfile=/opt/rivetline/profile
RUN test -r "$Cloud__ApplicationProfile/application.json" && test -z "$(find "$Cloud__ApplicationProfile" ! -readable -print -quit)"
